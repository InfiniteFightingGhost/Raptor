using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace Raptor
{
    /// <summary>
    /// Core register-based virtual machine interpreter designed for zero garbage collection allocations,
    /// stack-allocated register files, pinned bytecode arrays, and ultra-low latency FFI execution.
    /// </summary>
    /// <remarks>
    /// The virtual machine operates on 256 virtual registers warm in L1 cache and dispatches 32-bit bit-packed instructions.
    /// </remarks>
    public unsafe class VirtualMachine : IDisposable
    {
        private uint[] _instructions = null!;
        private double[] _constants = null!;
        private uint[] _methods = null!;
        private int _heapSize;
        private uint _heapHeader = 0;
        private byte[] _heap;
        private uint _rngState = 2463534215; // RNG seed
        private char[] _outBuffer = new char[256];
        private ulong _gas;

        public ulong GasLimit
        {
            get => _gas;
            set => _gas = value;
        }

        public int HeapSize => _heapSize;

        public VirtualMachine(ulong gasLimit = 1_000_000_000, int heapSize = 512 * 1024)
        {
            _gas = gasLimit;
            _heapSize = heapSize;
            _heap = new byte[_heapSize];
        }

        private readonly Dictionary<ushort, HostFFIDelegate> _registeredHostMethods = new();
        private HostFFIDelegate[] _registeredHostMethodsArray = new HostFFIDelegate[1024];
        private unsafe delegate* managed<ref VMState, void>[] _managedHostMethodsArray =
            new delegate* managed<ref VMState, void>[1024];
        private readonly double[] _registers = new double[256];

        // GCHandles for pinning non-arena arrays to avoid hot-path fixed blocks
        private GCHandle _methodsHandle;
        private GCHandle _heapHandle;
        private GCHandle _outBufferHandle;

        // 4K-aligned native arena holding registers (+0x000), constants (+0x800),
        // and instructions (+0xC00+) at disjoint 4K-page offsets to eliminate 4K aliasing.
        private byte* _arenaPtr;
        private nuint _arenaCapacity;

        private uint* _instPtr;
        private double* _constPtr;
        private uint* _methodsPtr;
        private byte* _heapPtr;
        private char* _outBufferPtr;
        private double* _regPtr;

        private void FreeHandles()
        {
            if (_methodsHandle.IsAllocated)
                _methodsHandle.Free();
            if (_heapHandle.IsAllocated)
                _heapHandle.Free();
            if (_outBufferHandle.IsAllocated)
                _outBufferHandle.Free();
        }

        private void FreeArena()
        {
            if (_arenaPtr != null)
            {
                NativeMemory.AlignedFree(_arenaPtr);
                _arenaPtr = null;
                _arenaCapacity = 0;
                _regPtr = null;
                _constPtr = null;
                _instPtr = null;
            }
        }

        public void Dispose()
        {
            FreeHandles();
            FreeArena();
            GC.SuppressFinalize(this);
        }

        ~VirtualMachine()
        {
            FreeHandles();
            FreeArena();
        }

        public void SetRegister(int index, double value)
        {
            _registers[index] = value;
            if (_regPtr != null)
                _regPtr[index] = value;
        }

        public double GetRegister(int index)
        {
            return _regPtr != null ? _regPtr[index] : _registers[index];
        }

        public void RegisterHostMethod(ushort methodIndex, HostFFIDelegate del)
        {
            _registeredHostMethods[methodIndex] = del;
            if (methodIndex >= _registeredHostMethodsArray.Length)
            {
                int newSize = Math.Max(methodIndex + 1, _registeredHostMethodsArray.Length * 2);
                var newArray = new HostFFIDelegate[newSize];
                _registeredHostMethodsArray.CopyTo(newArray, 0);
                _registeredHostMethodsArray = newArray;
            }
            _registeredHostMethodsArray[methodIndex] = del;
        }

        public unsafe void RegisterHostMethod(
            ushort methodIndex,
            delegate* managed<ref VMState, void> del
        )
        {
            if (methodIndex >= _managedHostMethodsArray.Length)
            {
                int newSize = Math.Max(methodIndex + 1, _managedHostMethodsArray.Length * 2);
                var newArray = new delegate* managed<ref VMState, void>[newSize];
                Array.Copy(_managedHostMethodsArray, newArray, _managedHostMethodsArray.Length);
                _managedHostMethodsArray = newArray;
            }
            _managedHostMethodsArray[methodIndex] = del;

            // Ensure LoadProgram sets the FFI bit and fallback delegate works
            if (!_registeredHostMethods.ContainsKey(methodIndex))
            {
                HostFFIDelegate fallback = (ref VMState state) => del(ref state);
                _registeredHostMethods[methodIndex] = fallback;
                if (methodIndex >= _registeredHostMethodsArray.Length)
                {
                    int newSize = Math.Max(methodIndex + 1, _registeredHostMethodsArray.Length * 2);
                    var newArray = new HostFFIDelegate[newSize];
                    _registeredHostMethodsArray.CopyTo(newArray, 0);
                    _registeredHostMethodsArray = newArray;
                }
                _registeredHostMethodsArray[methodIndex] = fallback;
            }
        }

        /// <summary>
        /// Registers all host FFI methods from an <see cref="FFIHostTable"/>.
        /// </summary>
        public void RegisterHostTable(FFIHostTable table)
        {
            foreach (var (_, (index, callback)) in table.Methods)
            {
                RegisterHostMethod(index, callback);
            }
            foreach (var pair in table.UnmanagedCallbacks)
            {
                unsafe
                {
                    RegisterHostMethod(pair.Key, (delegate* managed<ref VMState, void>)pair.Value);
                }
            }
        }

        public delegate void HostFFIDelegate(ref VMState state);

        public Span<double> GetDoubleSpan(double registerValue, int count) =>
            new Span<double>((void*)(ulong)registerValue, count);

        public Span<byte> GetByteSpan(double registerValue, int count) =>
            new Span<byte>((void*)(ulong)registerValue, count);

        public Span<double> GetDoubleSpanFromOffset(uint offset, int count)
        {
            fixed (byte* heapPtr = _heap)
                return new Span<double>(heapPtr + offset, count);
        }

        public Span<byte> GetByteSpanFromOffset(uint offset, int count)
        {
            fixed (byte* heapPtr = _heap)
                return new Span<byte>(heapPtr + offset, count);
        }

        ///<summary>
        ///Loads a <see cref="VMChunk"/> into the VM in order to set its starting state.
        ///</summary>
        public void LoadProgram(VMChunk chunk)
        {
            if (_methodsHandle.IsAllocated)
                _methodsHandle.Free();
            Array.Clear(_registers, 0, _registers.Length);

            _instructions = chunk.Instructions;
            _constants = chunk.Constants;
            _methods = chunk.MethodTable;

            foreach (var pair in _registeredHostMethods)
            {
                if ((_methods[pair.Key] & 0x80000000) == 0)
                {
                    _methods[pair.Key] = pair.Key | 0x80000000;
                }
            }

            // Place registers (+0x000, 2 KB), constants (+0x800), and instructions (+0xC00+)
            // inside a single 4096-byte-aligned native arena so their low-12-bit 4K offsets
            // are disjoint and cannot trigger false store-to-load (4K aliasing) stalls.
            const nuint regBytes = 256 * sizeof(double); // 0x000..0x7FF
            const nuint constOffset = 2048; // 0x800
            nuint constBytes = (nuint)_constants.Length * sizeof(double);
            nuint instBytes = (nuint)_instructions.Length * sizeof(uint);
            nuint instOffset = (constOffset + constBytes + 63u) & ~(nuint)63u;
            if (instOffset < 3072) // 0xC00
                instOffset = 3072;
            nuint totalBytes = instOffset + instBytes;
            if (totalBytes < 4096)
                totalBytes = 4096;

            if (_arenaPtr == null || _arenaCapacity < totalBytes)
            {
                FreeArena();
                _arenaPtr = (byte*)NativeMemory.AlignedAlloc(totalBytes, 4096);
                _arenaCapacity = totalBytes;
            }

            _regPtr = (double*)_arenaPtr;
            _constPtr = (double*)(_arenaPtr + constOffset);
            _instPtr = (uint*)(_arenaPtr + instOffset);

            NativeMemory.Clear(_regPtr, regBytes);
            if (_constants.Length > 0)
            {
                new ReadOnlySpan<double>(_constants).CopyTo(
                    new Span<double>(_constPtr, _constants.Length)
                );
            }
            if (_instructions.Length > 0)
            {
                new ReadOnlySpan<uint>(_instructions).CopyTo(
                    new Span<uint>(_instPtr, _instructions.Length)
                );
            }

            _methodsHandle = GCHandle.Alloc(_methods, GCHandleType.Pinned);
            _methodsPtr = (uint*)_methodsHandle.AddrOfPinnedObject();

            if (!_heapHandle.IsAllocated)
            {
                _heapHandle = GCHandle.Alloc(_heap, GCHandleType.Pinned);
                _heapPtr = (byte*)_heapHandle.AddrOfPinnedObject();
            }
            if (!_outBufferHandle.IsAllocated)
            {
                _outBufferHandle = GCHandle.Alloc(_outBuffer, GCHandleType.Pinned);
                _outBufferPtr = (char*)_outBufferHandle.AddrOfPinnedObject();
            }
        }

        ///<summary>
        ///This is the main performance focused run method in this VM.
        ///</summary>
        ///<remarks>
        ///The program counter is kept in the local <c>ip</c> instead of <see cref="VMState.Ip"/> so
        ///RyuJIT can keep it in a register: a field of <see cref="VMState"/> is spilled to the stack
        ///because the struct is passed by <c>ref</c> to the opcode handlers. Handlers that move the
        ///counter take a <c>ref uint* ip</c>, and handlers that can raise a <see cref="VMPanicException"/>
        ///receive <c>ip</c> so the error reports its instruction offset (carried on the exception and
        ///read by the <c>catch</c>). The local is deliberately never referenced from the <c>catch</c>
        ///block: a local used in an exception handler is forced to memory, which would undo this.
        ///</remarks>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public unsafe ExecutionResult RunFast()
        {
            double* RegPtr = _regPtr;
            uint* ip = _instPtr;
            double* reg = _regPtr;
            double* cst = _constPtr;
            nint cstDiff = (nint)cst - (nint)reg;
            // Store (gas - 1) so each branch only needs a single macro-fused `--gasRemaining == 0`
            // check (preserving exact `gas <= 1` panic semantics, including when _gas == 0 or 1).
            ulong gas = _gas > 1 ? _gas - 1 : 0;
            StackFrame* framePtr = stackalloc StackFrame[32];
            {
                *(uint*)_heapPtr = 0xFFFFFFFF;
                *(uint*)(_heapPtr + 4) = (uint)_heapSize;
                VMState state = new VMState
                {
                    RegPtr = RegPtr,
                    ConstPtr = _constPtr,
                    MethodTablePtr = _methodsPtr,
                    InstPtr = _instPtr,
                    Ip = _instPtr,
                    HeapPtr = _heapPtr,
                    FreeBlockHeaderPointer = _heapHeader,
                    CallStackPtr = framePtr,
                    CallStackLimit = framePtr + 32,
                    RngState = _rngState,
                    OutBufferPtr = _outBufferPtr,
                    OutBufferCapacity = _outBuffer.Length,
                    OutBufferOffset = 0,
                    Gas = _gas,
                };
                try
                {
                    while (true)
                    {
                        uint raw = *ip;
                        ip++;
                        Instruction instruction = new Instruction(raw);
                        switch (instruction.Op)
                        {
                            case OpCode.LOADC:
                                ExecuteLoadC(instruction, ref state, reg, cst);
                                break;
                            case OpCode.MOVE:
                                ExecuteMove(instruction, ref state, reg, cst);
                                break;
                            case OpCode.UNM:
                                ExecuteUnm(instruction, ref state, reg, cst);
                                break;
                            case OpCode.SWAP:
                                ExecuteSwap(instruction, ref state, reg, cst);
                                break;
                            case OpCode.ADD:
                                ExecuteAdd(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.SUB:
                                ExecuteSub(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.MUL:
                                ExecuteMul(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.DIV:
                                ExecuteDiv(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.POW:
                                ExecutePow(instruction, ref state, reg, cst);
                                break;
                            case OpCode.SQRT:
                                ExecuteSqrt(instruction, ref state, reg, cst);
                                break;
                            case OpCode.FISR:
                                ExecuteFisr(instruction, ref state, reg, cst);
                                break;
                            case OpCode.JUMP:
                                ExecuteJump(instruction, ref state, ref ip, ref gas);
                                break;
                            case OpCode.CALL:
                                ExecuteCallOrFFI(
                                    instruction,
                                    ref state,
                                    ref ip,
                                    ref gas,
                                    ref reg,
                                    this
                                );
                                cstDiff = (nint)cst - (nint)reg;
                                break;
                            case OpCode.RETURN:
                                ExecuteReturn(instruction, ref state, ref ip, ref reg);
                                cstDiff = (nint)cst - (nint)reg;
                                break;
                            case OpCode.PRINT:
                                ExecutePrint(instruction, ref state, reg, cst);
                                break;
                            case OpCode.PRINTA:
                                ExecutePrintA(instruction, ref state, reg, cst);
                                break;
                            case OpCode.EQ:
                                ExecuteEq(instruction, ref state, ref ip, reg, cstDiff);
                                break;
                            case OpCode.LT:
                                ExecuteLt(instruction, ref state, ref ip, reg, cstDiff);
                                break;
                            case OpCode.LE:
                                ExecuteLe(instruction, ref state, ref ip, reg, cstDiff);
                                break;
                            case OpCode.HALT:
                                ExecuteHalt(instruction, ref state, reg, cst);
                                _rngState = state.RngState;
                                new ReadOnlySpan<double>(RegPtr, 256).CopyTo(_registers);

                                return new ExecutionResult
                                {
                                    Status = VMStatus.Halted,
                                    IpOffset = (int)(ip - _instPtr - 1),
                                    RegistersSnapshot = _registers,
                                    CallStackSnapshot = Array.Empty<StackFrame>(),
                                    ErrorMessage = null,
                                };
                            case OpCode.RAND:
                                ExecuteRand(instruction, ref state, reg, cst);
                                break;
                            case OpCode.FOR:
                                ExecuteFor(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                            case OpCode.NEWARR:
                                ExecuteNewArray(instruction, ref state, ip, reg, cst);
                                break;
                            case OpCode.SETARR:
                                ExecuteSetArray(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.SETARRA:
                                ExecuteSetArrayASCII(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.GETARR:
                                ExecuteGetArray(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.GETARRA:
                                ExecuteGetArrayASCII(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.FREEARR:
                                ExecuteFreeArray(instruction, ref state, reg, cst);
                                break;
                            case OpCode.BINAND:
                                ExecuteBinaryAnd(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINOR:
                                ExecuteBinaryOr(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINXOR:
                                ExecuteBinaryXor(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINLSH:
                                ExecuteBinaryLeftShift(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINRSH:
                                ExecuteBinaryRightShift(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.MOD:
                                ExecuteMod(instruction, ref state, ip, reg, cst);
                                break;
                            case OpCode.LENARR:
                                ExecuteLenArray(instruction, ref state, ip, reg, cst);
                                break;
                            case OpCode.JLT:
                                ExecuteJlt(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                            case OpCode.JLE:
                                ExecuteJle(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                            case OpCode.JEQ:
                                ExecuteJeq(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                        }
                    }
                }
                catch (VMPanicException ex)
                {
                    _rngState = state.RngState;

                    double[] regSnapshot = new double[256];
                    new ReadOnlySpan<double>(RegPtr, 256).CopyTo(regSnapshot);

                    int stackCount = (int)(state.CallStackPtr - framePtr);
                    StackFrame[] stackSnapshot = new StackFrame[stackCount];
                    for (int i = 0; i < stackCount; i++)
                    {
                        stackSnapshot[i] = framePtr[i];
                    }

                    return new ExecutionResult
                    {
                        Status = ex.Status,
                        IpOffset = ex.IpOffset,
                        RegistersSnapshot = regSnapshot,
                        CallStackSnapshot = stackSnapshot,
                        ErrorMessage = ex.Message,
                    };
                }
            }
        }

        ///<summary>
        ///This is the execution method used for profiling purposes.
        ///</summary>
        public unsafe ExecutionResult RunProfile(
            ulong[] opcodeCounters,
            out ulong totalInstructions
        )
        {
            Array.Clear(opcodeCounters, 0, opcodeCounters.Length);
            totalInstructions = 0;
            double* RegPtr = _regPtr;
            uint* ip = _instPtr;
            double* reg = _regPtr;
            double* cst = _constPtr;
            nint cstDiff = (nint)cst - (nint)reg;
            // Store (gas - 1) so each branch only needs a single macro-fused `--gasRemaining == 0`
            // check (preserving exact `gas <= 1` panic semantics, including when _gas == 0 or 1).
            ulong gas = _gas > 1 ? _gas - 1 : 0;
            StackFrame* framePtr = stackalloc StackFrame[32];
            {
                *(uint*)_heapPtr = 0xFFFFFFFF;
                *(uint*)(_heapPtr + 4) = (uint)_heapSize;
                VMState state = new VMState
                {
                    RegPtr = RegPtr,
                    ConstPtr = _constPtr,
                    MethodTablePtr = _methodsPtr,
                    InstPtr = _instPtr,
                    Ip = _instPtr,
                    HeapPtr = _heapPtr,
                    FreeBlockHeaderPointer = _heapHeader,
                    CallStackPtr = framePtr,
                    CallStackLimit = framePtr + 32,
                    RngState = _rngState,
                    OutBufferPtr = _outBufferPtr,
                    OutBufferCapacity = _outBuffer.Length,
                    OutBufferOffset = 0,
                    Gas = _gas,
                };
                try
                {
                    while (true)
                    {
                        uint instVal = *ip++;
                        Instruction instruction = new Instruction(instVal);
                        opcodeCounters[(int)instruction.Op]++;
                        totalInstructions++;
                        switch (instruction.Op)
                        {
                            case OpCode.LOADC:
                                ExecuteLoadC(instruction, ref state, reg, cst);
                                break;
                            case OpCode.MOVE:
                                ExecuteMove(instruction, ref state, reg, cst);
                                break;
                            case OpCode.UNM:
                                ExecuteUnm(instruction, ref state, reg, cst);
                                break;
                            case OpCode.SWAP:
                                ExecuteSwap(instruction, ref state, reg, cst);
                                break;
                            case OpCode.ADD:
                                ExecuteAdd(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.SUB:
                                ExecuteSub(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.MUL:
                                ExecuteMul(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.DIV:
                                ExecuteDiv(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.POW:
                                ExecutePow(instruction, ref state, reg, cst);
                                break;
                            case OpCode.SQRT:
                                ExecuteSqrt(instruction, ref state, reg, cst);
                                break;
                            case OpCode.FISR:
                                ExecuteFisr(instruction, ref state, reg, cst);
                                break;
                            case OpCode.JUMP:
                                ExecuteJump(instruction, ref state, ref ip, ref gas);
                                break;
                            case OpCode.CALL:
                                ExecuteCallOrFFI(
                                    instruction,
                                    ref state,
                                    ref ip,
                                    ref gas,
                                    ref reg,
                                    this
                                );
                                cstDiff = (nint)cst - (nint)reg;
                                break;
                            case OpCode.RETURN:
                                ExecuteReturn(instruction, ref state, ref ip, ref reg);
                                cstDiff = (nint)cst - (nint)reg;
                                break;
                            case OpCode.PRINT:
                                ExecutePrint(instruction, ref state, reg, cst);
                                break;
                            case OpCode.PRINTA:
                                ExecutePrintA(instruction, ref state, reg, cst);
                                break;
                            case OpCode.EQ:
                                ExecuteEq(instruction, ref state, ref ip, reg, cstDiff);
                                break;
                            case OpCode.LT:
                                ExecuteLt(instruction, ref state, ref ip, reg, cstDiff);
                                break;
                            case OpCode.LE:
                                ExecuteLe(instruction, ref state, ref ip, reg, cstDiff);
                                break;
                            case OpCode.HALT:
                                ExecuteHalt(instruction, ref state, reg, cst);
                                _rngState = state.RngState;
                                new ReadOnlySpan<double>(RegPtr, 256).CopyTo(_registers);

                                return new ExecutionResult
                                {
                                    Status = VMStatus.Halted,
                                    IpOffset = (int)(ip - _instPtr - 1),
                                    RegistersSnapshot = _registers,
                                    CallStackSnapshot = Array.Empty<StackFrame>(),
                                    ErrorMessage = null,
                                    OpcodeCounters = opcodeCounters,
                                    TotalInstructions = totalInstructions,
                                };
                            case OpCode.RAND:
                                ExecuteRand(instruction, ref state, reg, cst);
                                break;
                            case OpCode.FOR:
                                ExecuteFor(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                            case OpCode.NEWARR:
                                ExecuteNewArray(instruction, ref state, ip, reg, cst);
                                break;
                            case OpCode.SETARR:
                                ExecuteSetArray(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.SETARRA:
                                ExecuteSetArrayASCII(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.GETARR:
                                ExecuteGetArray(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.GETARRA:
                                ExecuteGetArrayASCII(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.FREEARR:
                                ExecuteFreeArray(instruction, ref state, reg, cst);
                                break;
                            case OpCode.BINAND:
                                ExecuteBinaryAnd(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINOR:
                                ExecuteBinaryOr(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINXOR:
                                ExecuteBinaryXor(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINLSH:
                                ExecuteBinaryLeftShift(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINRSH:
                                ExecuteBinaryRightShift(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.MOD:
                                ExecuteMod(instruction, ref state, ip, reg, cst);
                                break;
                            case OpCode.LENARR:
                                ExecuteLenArray(instruction, ref state, ip, reg, cst);
                                break;
                            case OpCode.JLT:
                                ExecuteJlt(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                            case OpCode.JLE:
                                ExecuteJle(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                            case OpCode.JEQ:
                                ExecuteJeq(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                        }
                    }
                }
                catch (VMPanicException ex)
                {
                    _rngState = state.RngState;

                    double[] regSnapshot = new double[256];
                    new ReadOnlySpan<double>(RegPtr, 256).CopyTo(regSnapshot);

                    int stackCount = (int)(state.CallStackPtr - framePtr);
                    StackFrame[] stackSnapshot = new StackFrame[stackCount];
                    for (int i = 0; i < stackCount; i++)
                    {
                        stackSnapshot[i] = framePtr[i];
                    }

                    return new ExecutionResult
                    {
                        Status = ex.Status,
                        IpOffset = ex.IpOffset,
                        RegistersSnapshot = regSnapshot,
                        CallStackSnapshot = stackSnapshot,
                        ErrorMessage = ex.Message,
                        OpcodeCounters = opcodeCounters,
                        TotalInstructions = totalInstructions,
                    };
                }
            }
        }

        public delegate void DebugHook(ref VMState state, Instruction instruction);

        ///<summary>
        ///This is the run method used for debugging purposes.
        ///</summary>
        ///<param name="onInstructionExecuted">This is used to provide custom "between instruction" functionality for the programmer</param>
        ///<remarks>
        ///Absolutely never, under any circumstance, use this instead of <see cref="VirtualMachine.RunFast()"/> where speed matters and you know the code works.
        ///</remarks>
        public unsafe ExecutionResult RunDebug(DebugHook onInstructionExecuted)
        {
            double* RegPtr = _regPtr;
            uint* ip = _instPtr;
            double* reg = _regPtr;
            double* cst = _constPtr;
            nint cstDiff = (nint)cst - (nint)reg;
            // Store (gas - 1) so each branch only needs a single macro-fused `--gasRemaining == 0`
            // check (preserving exact `gas <= 1` panic semantics, including when _gas == 0 or 1).
            ulong gas = _gas > 1 ? _gas - 1 : 0;
            StackFrame* framePtr = stackalloc StackFrame[32];
            {
                *(uint*)_heapPtr = 0xFFFFFFFF;
                *(uint*)(_heapPtr + 4) = (uint)_heapSize;
                Console.Error.WriteLine("Starting VM in Debug Mode...");
                VMState state = new VMState
                {
                    RegPtr = RegPtr,
                    ConstPtr = _constPtr,
                    MethodTablePtr = _methodsPtr,
                    InstPtr = _instPtr,
                    Ip = _instPtr,
                    HeapPtr = _heapPtr,
                    FreeBlockHeaderPointer = _heapHeader,
                    CallStackPtr = framePtr,
                    CallStackLimit = framePtr + 32,
                    RngState = _rngState,
                    OutBufferPtr = _outBufferPtr,
                    OutBufferCapacity = _outBuffer.Length,
                    OutBufferOffset = 0,
                    Gas = _gas,
                };
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    while (true)
                    {
                        Instruction instruction = new Instruction(*ip++);
                        state.Ip = ip; // keep the debugger-facing snapshot current
                        state.RegPtr = reg;
                        state.Gas = gas + 1;
                        onInstructionExecuted?.Invoke(ref state, instruction);
                        reg = state.RegPtr;
                        cstDiff = (nint)cst - (nint)reg;
                        gas = state.Gas > 1 ? state.Gas - 1 : 0;

                        switch (instruction.Op)
                        {
                            case OpCode.LOADC:
                                ExecuteLoadC(instruction, ref state, reg, cst);
                                break;
                            case OpCode.MOVE:
                                ExecuteMove(instruction, ref state, reg, cst);
                                break;
                            case OpCode.UNM:
                                ExecuteUnm(instruction, ref state, reg, cst);
                                break;
                            case OpCode.SWAP:
                                ExecuteSwap(instruction, ref state, reg, cst);
                                break;
                            case OpCode.ADD:
                                ExecuteAdd(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.SUB:
                                ExecuteSub(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.MUL:
                                ExecuteMul(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.DIV:
                                ExecuteDiv(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.POW:
                                ExecutePow(instruction, ref state, reg, cst);
                                break;
                            case OpCode.SQRT:
                                ExecuteSqrt(instruction, ref state, reg, cst);
                                break;
                            case OpCode.FISR:
                                ExecuteFisr(instruction, ref state, reg, cst);
                                break;
                            case OpCode.JUMP:
                                ExecuteJump(instruction, ref state, ref ip, ref gas);
                                break;
                            case OpCode.CALL:
                                ExecuteCallOrFFI(
                                    instruction,
                                    ref state,
                                    ref ip,
                                    ref gas,
                                    ref reg,
                                    this
                                );
                                cstDiff = (nint)cst - (nint)reg;
                                break;
                            case OpCode.RETURN:
                                ExecuteReturn(instruction, ref state, ref ip, ref reg);
                                cstDiff = (nint)cst - (nint)reg;
                                break;
                            case OpCode.PRINT:
                                ExecutePrint(instruction, ref state, reg, cst);
                                break;
                            case OpCode.PRINTA:
                                ExecutePrintA(instruction, ref state, reg, cst);
                                break;
                            case OpCode.EQ:
                                ExecuteEq(instruction, ref state, ref ip, reg, cstDiff);
                                break;
                            case OpCode.LT:
                                ExecuteLt(instruction, ref state, ref ip, reg, cstDiff);
                                break;
                            case OpCode.LE:
                                ExecuteLe(instruction, ref state, ref ip, reg, cstDiff);
                                break;
                            case OpCode.HALT:
                                stopwatch.Stop();
                                ExecuteHalt(instruction, ref state, reg, cst);
                                _rngState = state.RngState;
                                new ReadOnlySpan<double>(RegPtr, 256).CopyTo(_registers);
                                Console.Error.WriteLine(
                                    $"Debug Execution time:{stopwatch.ElapsedMilliseconds} ms ({stopwatch.ElapsedTicks} ticks, {(stopwatch.Elapsed.Ticks / 10.0):F1} us)"
                                );

                                return new ExecutionResult
                                {
                                    Status = VMStatus.Halted,
                                    IpOffset = (int)(ip - _instPtr - 1),
                                    RegistersSnapshot = _registers,
                                    CallStackSnapshot = Array.Empty<StackFrame>(),
                                    ErrorMessage = null,
                                };
                            case OpCode.RAND:
                                ExecuteRand(instruction, ref state, reg, cst);
                                break;
                            case OpCode.FOR:
                                ExecuteFor(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                            case OpCode.NEWARR:
                                ExecuteNewArray(instruction, ref state, ip, reg, cst);
                                break;
                            case OpCode.SETARR:
                                ExecuteSetArray(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.SETARRA:
                                ExecuteSetArrayASCII(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.GETARR:
                                ExecuteGetArray(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.GETARRA:
                                ExecuteGetArrayASCII(instruction, ref state, ip, reg, cstDiff);
                                break;
                            case OpCode.FREEARR:
                                ExecuteFreeArray(instruction, ref state, reg, cst);
                                break;
                            case OpCode.BINAND:
                                ExecuteBinaryAnd(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINOR:
                                ExecuteBinaryOr(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINXOR:
                                ExecuteBinaryXor(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINLSH:
                                ExecuteBinaryLeftShift(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.BINRSH:
                                ExecuteBinaryRightShift(instruction, ref state, reg, cstDiff);
                                break;
                            case OpCode.MOD:
                                ExecuteMod(instruction, ref state, ip, reg, cst);
                                break;
                            case OpCode.LENARR:
                                ExecuteLenArray(instruction, ref state, ip, reg, cst);
                                break;
                            case OpCode.JLT:
                                ExecuteJlt(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                            case OpCode.JLE:
                                ExecuteJle(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                            case OpCode.JEQ:
                                ExecuteJeq(instruction, ref state, ref ip, ref gas, reg, cstDiff);
                                break;
                        }
                    }
                }
                catch (VMPanicException ex)
                {
                    stopwatch.Stop();
                    _rngState = state.RngState;

                    double[] regSnapshot = new double[256];
                    new ReadOnlySpan<double>(RegPtr, 256).CopyTo(regSnapshot);

                    int stackCount = (int)(state.CallStackPtr - framePtr);
                    StackFrame[] stackSnapshot = new StackFrame[stackCount];
                    for (int i = 0; i < stackCount; i++)
                    {
                        stackSnapshot[i] = framePtr[i];
                    }

                    return new ExecutionResult
                    {
                        Status = ex.Status,
                        IpOffset = ex.IpOffset,
                        RegistersSnapshot = regSnapshot,
                        CallStackSnapshot = stackSnapshot,
                        ErrorMessage = ex.Message,
                    };
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CallStackPush(ref StackFrame* stackFramePtr, StackFrame frame)
        {
            *stackFramePtr = frame;
            stackFramePtr++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static StackFrame CallStackPop(ref StackFrame* stackFramePtr)
        {
            stackFramePtr--;
            StackFrame frame = *stackFramePtr;
            return frame;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe ref double Reg(double* RegPtr, uint index)
        {
            return ref RegPtr[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe double ReadOperandC(double* reg, nint cstDiff, Instruction instruction)
        {
            // Bit 31 of instruction.Value is bit 8 of C (0 = register, 1 = constant).
            // Arithmetic right shift by 31 yields 0 (register) or -1 (constant).
            // Low 8 bits of C ((Value >> 23) & 255) are the verified index into the selected table.
            nint mask = (int)instruction.Value >> 31;
            double* src = (double*)((nint)reg + (cstDiff & mask));
            return src[(instruction.Value >> 23) & 255];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe double ReadOperandC(double* reg, double* cst, uint c)
        {
            return c < 256 ? reg[c] : cst[c - 256];
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe VMPanicException CreateGasExceeded(uint* ip, uint* instPtr) =>
            new VMPanicException(
                VMStatus.GasExceeded,
                (int)(ip - instPtr - 1),
                "VM ran out of instruction gas before finishing"
            );

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe VMPanicException CreateStackOverflow(uint* ip, uint* instPtr) =>
            new VMPanicException(
                VMStatus.StackOverflow,
                (int)(ip - instPtr - 1),
                "Call stack overflow"
            );

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe VMPanicException CreateDivByZero(uint* ip, uint* instPtr) =>
            new VMPanicException(
                VMStatus.DivisionByZero,
                (int)(ip - instPtr - 1),
                "Division by zero"
            );

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe VMPanicException CreateModByZero(uint* ip, uint* instPtr) =>
            new VMPanicException(
                VMStatus.DivisionByZero,
                (int)(ip - instPtr - 1),
                "Modulo by zero"
            );

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe VMPanicException CreateOutOfMemory(uint* ip, uint* instPtr) =>
            new VMPanicException(
                VMStatus.OutOfMemory,
                (int)(ip - instPtr - 1),
                "VM heap ran out of memory"
            );

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe VMPanicException CreateNullArray(uint* ip, uint* instPtr) =>
            new VMPanicException(
                VMStatus.HostError,
                (int)(ip - instPtr - 1),
                "Null reference exception: array pointer is null"
            );

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe VMPanicException CreateIndexOutOfBounds(
            uint* ip,
            uint* instPtr,
            double rawIndex,
            uint arrayLen
        ) =>
            new VMPanicException(
                VMStatus.HostError,
                (int)(ip - instPtr - 1),
                $"Index out of bounds exception: index {rawIndex} is out of bounds for array of length {arrayLen}"
            );

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteLoadC(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            byte a = instruction.A;
            uint constantIndex = instruction.Bx;
            Reg(reg, a) = cst[constantIndex];
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteMove(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            double val = reg[(byte)instruction.B];
            reg[instruction.A] = val;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteSwap(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            byte a = instruction.A;
            byte b = (byte)instruction.B;
            (Reg(reg, a), Reg(reg, b)) = (Reg(reg, b), Reg(reg, a));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteUnm(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            byte a = instruction.A;
            ushort b = instruction.B;
            double valB = Reg(reg, b);
            Reg(reg, a) = -valB;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteJump(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            ref ulong gas
        )
        {
            if (gas == 0)
                throw CreateGasExceeded(ip, state.InstPtr);
            gas--;
            ip += instruction.sBx25 - 1;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void ExecuteCallOrFFI(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            ref ulong gas,
            ref double* reg,
            VirtualMachine vm
        )
        {
            uint methodIndex = instruction.Bx;
            if ((state.MethodTablePtr[methodIndex] & 0x80000000) != 0)
            {
                byte start = instruction.A;
                state.RegPtr = reg + start;
                state.Ip = ip;
                state.Gas = gas + 1;
                var managedPtr = vm._managedHostMethodsArray[methodIndex];
                if (managedPtr != null)
                {
                    managedPtr(ref state);
                }
                else
                {
                    vm._registeredHostMethodsArray[methodIndex](ref state);
                }
                reg = state.RegPtr - start;
                state.RegPtr = reg;
                gas = state.Gas > 1 ? state.Gas - 1 : 0;
            }
            else
            {
                ExecuteCall(instruction, ref state, ref ip, ref gas, ref reg);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteCall(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            ref ulong gas,
            ref double* reg
        )
        {
            if (gas == 0)
                throw CreateGasExceeded(ip, state.InstPtr);
            gas--;
            if (state.CallStackPtr >= state.CallStackLimit)
                throw CreateStackOverflow(ip, state.InstPtr);
            byte start = instruction.A;
            uint methodIndex = instruction.Bx;
            // ip >= state.InstPtr always; unsigned byte-delta >> 2 avoids signed-div fixup.
            int currentPcIndex = (int)((nuint)((byte*)ip - (byte*)state.InstPtr) >> 2);
            StackFrame frame = new StackFrame(currentPcIndex, reg);
            CallStackPush(ref state.CallStackPtr, frame);
            reg += start;

            ip = state.InstPtr + (int)state.MethodTablePtr[methodIndex];
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteReturn(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            ref double* reg
        )
        {
            byte start = instruction.A;
            byte end = (byte)instruction.B;
            if (start == end)
            {
                reg[0] = reg[start];
            }
            else
            {
                byte count = (byte)(end - start);
                for (uint i = 0; i <= count; i++)
                {
                    reg[i] = reg[start + i];
                }
            }
            StackFrame frame = CallStackPop(ref state.CallStackPtr);
            reg = frame.PreviousRegPtr;
            ip = state.InstPtr + frame.ReturnPC;

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteAdd(
            Instruction instruction,
            ref VMState state,
            double* reg,
            nint cstDiff
        )
        {
            byte a = instruction.A;
            ushort b = instruction.B;
            double valB = Reg(reg, b);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Reg(reg, a) = valB + valC;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteSub(
            Instruction instruction,
            ref VMState state,
            double* reg,
            nint cstDiff
        )
        {
            byte a = instruction.A;
            ushort b = instruction.B;
            double valB = Reg(reg, b);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Reg(reg, a) = valB - valC;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteMul(
            Instruction instruction,
            ref VMState state,
            double* reg,
            nint cstDiff
        )
        {
            byte a = instruction.A;
            ushort b = instruction.B;
            double valB = Reg(reg, b);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Reg(reg, a) = valB * valC;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteDiv(
            Instruction instruction,
            ref VMState state,
            uint* ip,
            double* reg,
            nint cstDiff
        )
        {
            byte a = instruction.A;
            ushort b = instruction.B;
            double valB = Reg(reg, b);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            if (valC == 0.0)
                throw CreateDivByZero(ip, state.InstPtr);
            Reg(reg, a) = valB / valC;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static unsafe bool ExecutePow(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            byte a = instruction.A;
            ushort b = instruction.B;
            double valB = Reg(reg, b);
            double valC = ReadOperandC(reg, cst, instruction.C);
            Reg(reg, a) = Math.Pow(valB, valC);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static unsafe bool ExecuteMod(
            Instruction instruction,
            ref VMState state,
            uint* ip,
            double* reg,
            double* cst
        )
        {
            byte a = instruction.A;
            ushort b = instruction.B;
            double valB = Reg(reg, b);
            double valC = ReadOperandC(reg, cst, instruction.C);
            if (valC == 0.0)
                throw CreateModByZero(ip, state.InstPtr);
            Reg(reg, a) = valB % valC;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteEq(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            double* reg,
            nint cstDiff
        )
        {
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            if ((instruction.Value & (0xFFu << 7)) == 0)
            {
                if (valB != valC)
                    ip++;
            }
            else if (valB == valC)
            {
                ip++;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteLt(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            double* reg,
            nint cstDiff
        )
        {
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            if ((instruction.Value & (0xFFu << 7)) == 0)
            {
                if (!(valB < valC))
                    ip++;
            }
            else if (valB < valC)
            {
                ip++;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteLe(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            double* reg,
            nint cstDiff
        )
        {
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            if ((instruction.Value & (0xFFu << 7)) == 0)
            {
                if (!(valB <= valC))
                    ip++;
            }
            else if (valB <= valC)
            {
                ip++;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteJlt(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            ref ulong gas,
            double* reg,
            nint cstDiff
        )
        {
            if (gas == 0)
                throw CreateGasExceeded(ip, state.InstPtr);
            gas--;
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Instruction payload = new Instruction(*ip++);
            if ((instruction.Value & (0xFFu << 7)) == 0)
            {
                if (valB < valC)
                    ip += payload.sBx25;
            }
            else if (!(valB < valC))
            {
                ip += payload.sBx25;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteJle(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            ref ulong gas,
            double* reg,
            nint cstDiff
        )
        {
            if (gas == 0)
                throw CreateGasExceeded(ip, state.InstPtr);
            gas--;
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Instruction payload = new Instruction(*ip++);
            if ((instruction.Value & (0xFFu << 7)) == 0)
            {
                if (valB <= valC)
                    ip += payload.sBx25;
            }
            else if (!(valB <= valC))
            {
                ip += payload.sBx25;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteJeq(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            ref ulong gas,
            double* reg,
            nint cstDiff
        )
        {
            if (gas == 0)
                throw CreateGasExceeded(ip, state.InstPtr);
            gas--;
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Instruction payload = new Instruction(*ip++);
            if ((instruction.Value & (0xFFu << 7)) == 0)
            {
                if (valB == valC)
                    ip += payload.sBx25;
            }
            else if (valB != valC)
            {
                ip += payload.sBx25;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe void FlushOutput(ref VMState state)
        {
            if (state.OutBufferOffset > 0)
            {
                Console.Out.Write(
                    new ReadOnlySpan<char>(state.OutBufferPtr, state.OutBufferOffset)
                );
                state.OutBufferOffset = 0;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static unsafe bool ExecutePrint(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            uint b = (uint)instruction.B;
            double valB = Reg(reg, b);

            if (state.OutBufferCapacity - state.OutBufferOffset < 48)
            {
                FlushOutput(ref state);
            }

            Span<char> span = new Span<char>(
                state.OutBufferPtr + state.OutBufferOffset,
                state.OutBufferCapacity - state.OutBufferOffset
            );
            if (
                valB.TryFormat(
                    span,
                    out int charsWritten,
                    default,
                    System.Globalization.CultureInfo.InvariantCulture
                )
            )
            {
                state.OutBufferOffset += charsWritten;
                state.OutBufferPtr[state.OutBufferOffset++] = '\n';
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static unsafe bool ExecutePrintA(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            uint b = (uint)instruction.B;
            double valB = Reg(reg, b);

            if (state.OutBufferCapacity - state.OutBufferOffset < 4)
            {
                FlushOutput(ref state);
            }

            state.OutBufferPtr[state.OutBufferOffset++] = (char)valB;
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static unsafe bool ExecuteHalt(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            FlushOutput(ref state);
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteRand(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            uint x = state.RngState;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            state.RngState = x;
            Reg(reg, instruction.A) = x * 2.3283064365386963e-10;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteSqrt(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            byte a = instruction.A;
            ushort b = instruction.B;
            double valB = Reg(reg, b);
            Reg(reg, a) = Math.Sqrt(valB);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteFisr(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            byte a = instruction.A;
            ushort b = instruction.B;
            double valB = Reg(reg, b);
            long i;
            double x2,
                y;
            const float threehalfs = 1.5F;

            x2 = valB * 0.5d;
            y = valB;
            i = *(long*)&y; // evil floating point bit level hacking
            i = 0x5fe6eb50c7b537a9 - (i >> 1); // what the fuck?
            y = *(double*)&i;
            y = y * (threehalfs - (x2 * y * y)); // 1st iteration
            y = y * (threehalfs - (x2 * y * y)); // 2nd iteration, this can be removed
            Reg(reg, a) = y;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteFor(
            Instruction instruction,
            ref VMState state,
            ref uint* ip,
            ref ulong gas,
            double* reg,
            nint cstDiff
        )
        {
            if (gas == 0)
                throw CreateGasExceeded(ip, state.InstPtr);
            gas--;
            byte index = instruction.A;
            double valIndex = Reg(reg, index);
            double valMax = Reg(reg, instruction.B);
            double valStep = ReadOperandC(reg, cstDiff, instruction);
            valIndex += valStep;
            Reg(reg, index) = valIndex;
            Instruction secondInst = new Instruction(*ip++);
            byte condition = secondInst.A;
            bool conditionMet;
            if (condition == 0)
            {
                conditionMet = valIndex < valMax;
            }
            else
            {
                conditionMet = condition switch
                {
                    1 => valIndex > valMax,
                    2 => valIndex <= valMax,
                    3 => valIndex >= valMax,
                    4 => valIndex == valMax,
                    5 => valIndex != valMax,
                    _ => false,
                };
            }
            if (conditionMet)
            {
                ip += secondInst.sBx17;
            }
            return true;
        }

        /*
         * Thoughts and prayers
         * 1 free block and zero allocated arrays: done
         *
         */
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteNewArray(
            Instruction instruction,
            ref VMState state,
            uint* ip,
            double* reg,
            double* cst
        )
        {
            byte pointerAddress = instruction.A;
            uint size = instruction.B;
            uint valSize = (uint)Reg(reg, size);
            uint valSizeBytes = valSize * 8;
            uint requiredBytes = valSizeBytes + 4;

            uint prevAddress = 0xFFFFFFFF;
            uint currAddress = 0xFFFFFFFF;
            uint nextAddress = state.FreeBlockHeaderPointer;
            uint blockSize = 0;
            while (nextAddress != 0xFFFFFFFF)
            {
                prevAddress = currAddress;
                currAddress = nextAddress;
                nextAddress = *(uint*)(state.HeapPtr + nextAddress);
                blockSize = *(uint*)(state.HeapPtr + currAddress + 4);
                if (blockSize >= requiredBytes)
                    break;
            }
            if (currAddress == 0xFFFFFFFF || blockSize < requiredBytes)
                throw CreateOutOfMemory(ip, state.InstPtr);

            if (blockSize >= requiredBytes + 8)
            {
                uint remainingFreeAddress = currAddress + requiredBytes;
                uint remainingFreeSize = blockSize - requiredBytes;

                if (prevAddress != 0xFFFFFFFF)
                    *(uint*)(state.HeapPtr + prevAddress) = remainingFreeAddress;
                else
                {
                    state.FreeBlockHeaderPointer = remainingFreeAddress;
                }

                *(uint*)(state.HeapPtr + remainingFreeAddress) = nextAddress;
                *(uint*)(state.HeapPtr + remainingFreeAddress + 4) = remainingFreeSize;

                *(uint*)(state.HeapPtr + currAddress) = requiredBytes;
                Reg(reg, pointerAddress) = (double)(ulong)(state.HeapPtr + currAddress + 4);
            }
            else
            {
                if (prevAddress != 0xFFFFFFFF)
                    *(uint*)(state.HeapPtr + prevAddress) = nextAddress;
                else
                    state.FreeBlockHeaderPointer = nextAddress;

                *(uint*)(state.HeapPtr + currAddress) = blockSize;
                Reg(reg, pointerAddress) = (double)(ulong)(state.HeapPtr + currAddress + 4);
            }
            byte* bodyPtr = state.HeapPtr + currAddress + 4;
            if (valSizeBytes > 0)
            {
                Unsafe.InitBlockUnaligned(bodyPtr, 0, valSizeBytes);
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteFreeArray(
            Instruction instruction,
            ref VMState state,
            double* reg,
            double* cst
        )
        {
            byte registerAddress = instruction.A;
            byte* arrayPtr = (byte*)(ulong)Reg(reg, registerAddress);
            if (arrayPtr == null)
                return true;
            uint realAddress = (uint)(arrayPtr - state.HeapPtr) - 4;
            uint freedSizeBytes = *(uint*)(state.HeapPtr + realAddress);
            uint leftBlock = 0xFFFFFFFF;
            uint rightBlock = state.FreeBlockHeaderPointer;
            while (rightBlock != 0xFFFFFFFF && rightBlock < realAddress)
            {
                leftBlock = rightBlock;
                rightBlock = *(uint*)(state.HeapPtr + rightBlock); // Read the Next pointer
            }
            *(uint*)(state.HeapPtr + realAddress) = rightBlock;
            *(uint*)(state.HeapPtr + realAddress + 4) = freedSizeBytes;
            if (leftBlock == 0xFFFFFFFF)
                state.FreeBlockHeaderPointer = realAddress;
            else
                *(uint*)(state.HeapPtr + leftBlock) = realAddress;

            if (rightBlock != 0xFFFFFFFF && realAddress + freedSizeBytes == rightBlock)
            {
                uint rightSize = *(uint*)(state.HeapPtr + rightBlock + 4);

                freedSizeBytes += rightSize;
                *(uint*)(state.HeapPtr + realAddress + 4) = freedSizeBytes;

                uint blockAfterRight = *(uint*)(state.HeapPtr + rightBlock);
                *(uint*)(state.HeapPtr + realAddress) = blockAfterRight;

                rightBlock = blockAfterRight;
            }
            if (leftBlock != 0xFFFFFFFF)
            {
                uint leftSize = *(uint*)(state.HeapPtr + leftBlock + 4);

                if (leftBlock + leftSize == realAddress)
                {
                    *(uint*)(state.HeapPtr + leftBlock + 4) = leftSize + freedSizeBytes;
                    *(uint*)(state.HeapPtr + leftBlock) = rightBlock;
                }
            }
            Reg(reg, registerAddress) = 0;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint FastTruncateNonNegativeIndex(double rawIndex) =>
            Sse2.IsSupported
                ? (uint)Sse2.ConvertToInt32WithTruncation(Vector128.CreateScalarUnsafe(rawIndex))
                : (uint)rawIndex;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteSetArray(
            Instruction instruction,
            ref VMState state,
            uint* ip,
            double* reg,
            nint cstDiff
        )
        {
            byte pointerAddress = instruction.A;
            ushort index = instruction.B;
            double rawIndex = Reg(reg, index);
            double valValue = ReadOperandC(reg, cstDiff, instruction);
            byte* destinationPtr = (byte*)(ulong)Reg(reg, pointerAddress);
            if (destinationPtr == null)
                throw CreateNullArray(ip, state.InstPtr);
            uint totalBytes = *(uint*)(destinationPtr - 4);
            uint arrayLen = totalBytes >= 4 ? (totalBytes - 4) >> 3 : 0;
            if (rawIndex < 0 || rawIndex >= arrayLen)
                throw CreateIndexOutOfBounds(ip, state.InstPtr, rawIndex, arrayLen);
            uint valIndex = FastTruncateNonNegativeIndex(rawIndex);
            *(double*)(destinationPtr + (valIndex * 8)) = valValue;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteSetArrayASCII(
            Instruction instruction,
            ref VMState state,
            uint* ip,
            double* reg,
            nint cstDiff
        )
        {
            byte pointerAddress = instruction.A;
            ushort index = instruction.B;
            double rawIndex = Reg(reg, index);
            double valValue = ReadOperandC(reg, cstDiff, instruction);
            byte* destinationPtr = (byte*)(ulong)Reg(reg, pointerAddress);
            if (destinationPtr == null)
                throw CreateNullArray(ip, state.InstPtr);
            uint totalBytes = *(uint*)(destinationPtr - 4);
            uint arrayLen = totalBytes >= 4 ? totalBytes - 4 : 0;
            if (rawIndex < 0 || rawIndex >= arrayLen)
                throw CreateIndexOutOfBounds(ip, state.InstPtr, rawIndex, arrayLen);
            uint valIndex = FastTruncateNonNegativeIndex(rawIndex);
            *(destinationPtr + valIndex) = (byte)valValue;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteGetArray(
            Instruction instruction,
            ref VMState state,
            uint* ip,
            double* reg,
            nint cstDiff
        )
        {
            byte destination = instruction.A;
            ushort register = instruction.B;
            byte* addressPtr = (byte*)(ulong)Reg(reg, register);
            if (addressPtr == null)
                throw CreateNullArray(ip, state.InstPtr);
            double rawIndex = ReadOperandC(reg, cstDiff, instruction);
            uint totalBytes = *(uint*)(addressPtr - 4);
            uint arrayLen = totalBytes >= 4 ? (totalBytes - 4) >> 3 : 0;
            if (rawIndex < 0 || rawIndex >= arrayLen)
                throw CreateIndexOutOfBounds(ip, state.InstPtr, rawIndex, arrayLen);
            uint valIndex = FastTruncateNonNegativeIndex(rawIndex);

            Reg(reg, destination) = *(double*)(addressPtr + (valIndex * 8));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteGetArrayASCII(
            Instruction instruction,
            ref VMState state,
            uint* ip,
            double* reg,
            nint cstDiff
        )
        {
            byte destination = instruction.A;
            ushort register = instruction.B;
            byte* addressPtr = (byte*)(ulong)Reg(reg, register);
            if (addressPtr == null)
                throw CreateNullArray(ip, state.InstPtr);
            double rawIndex = ReadOperandC(reg, cstDiff, instruction);
            uint totalBytes = *(uint*)(addressPtr - 4);
            uint arrayLen = totalBytes >= 4 ? totalBytes - 4 : 0;
            if (rawIndex < 0 || rawIndex >= arrayLen)
                throw CreateIndexOutOfBounds(ip, state.InstPtr, rawIndex, arrayLen);
            uint valIndex = FastTruncateNonNegativeIndex(rawIndex);

            Reg(reg, destination) = *(addressPtr + valIndex);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteBinaryAnd(
            Instruction instruction,
            ref VMState state,
            double* reg,
            nint cstDiff
        )
        {
            byte a = instruction.A;
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Reg(reg, a) = (double)((long)valB & (long)valC);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteBinaryOr(
            Instruction instruction,
            ref VMState state,
            double* reg,
            nint cstDiff
        )
        {
            byte a = instruction.A;
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Reg(reg, a) = (double)((long)valB | (long)valC);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteBinaryXor(
            Instruction instruction,
            ref VMState state,
            double* reg,
            nint cstDiff
        )
        {
            byte a = instruction.A;
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Reg(reg, a) = (double)((long)valB ^ (long)valC);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteBinaryLeftShift(
            Instruction instruction,
            ref VMState state,
            double* reg,
            nint cstDiff
        )
        {
            byte a = instruction.A;
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Reg(reg, a) = (double)((long)valB << (int)valC);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteBinaryRightShift(
            Instruction instruction,
            ref VMState state,
            double* reg,
            nint cstDiff
        )
        {
            byte a = instruction.A;
            double valB = Reg(reg, instruction.B);
            double valC = ReadOperandC(reg, cstDiff, instruction);
            Reg(reg, a) = (double)((long)valB >> (int)valC);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe bool ExecuteLenArray(
            Instruction instruction,
            ref VMState state,
            uint* ip,
            double* reg,
            double* cst
        )
        {
            byte a = instruction.A;
            double valB = Reg(reg, instruction.B);
            byte* ptr = (byte*)(ulong)valB;
            if (ptr == null)
                throw CreateNullArray(ip, state.InstPtr);
            uint sizeInBytes = *(uint*)(ptr - 4);
            Reg(reg, a) = (double)((sizeInBytes - 4) >> 3);
            return true;
        }
    }
}
