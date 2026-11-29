![Raptor VM & Scripting Language](https://raw.githubusercontent.com/InfiniteFightingGhost/Raptor/main/raptor-banner.png)

# Raptor VM & Scripting Language

A high-throughput, zero-allocation, register-based virtual machine and scripting pipeline built for .NET 10.0 game engines and systems.

![.NET 10.0](https://img.shields.io/badge/.NET-10.0-blueviolet?style=flat-square)
![Performance MIPS](https://img.shields.io/badge/Performance-~950_MIPS-brightgreen?style=flat-square)
![Zero GC](https://img.shields.io/badge/GC-Zero_Managed_Allocations-blue?style=flat-square)
![FFI Overhead](https://img.shields.io/badge/FFI_Overhead-~5.5ns_Direct_Call-orange?style=flat-square)

## Overview

Raptor is a register-based virtual machine and scripting engine for .NET 10.0, designed for game engine hot loops. It includes RaptorScript (a high-level language), an optimizing compiler with source maps, a CLI toolchain, and a C# VM interpreter.

To avoid GC allocations during interpretation, registers are restricted to 64-bit doubles and pinned via `GCHandle` (256 virtual registers accessed through raw pointers, bypassing bounds checks and GC pressure). On a boost-enabled Zen 4 core at ~4.8 GHz this dispatches one VM instruction every ~1.05 ns, i.e. **≈950 MIPS** ([method and caveats](#instruction-throughput)).

## Installation

### .NET (NuGet)
Install the `Raptor.VM` package via .NET CLI:
```bash
dotnet add package Raptor.VM
```

### Unity (Package Manager)
Open Unity's Package Manager (`Window -> Package Manager`), select `Add package from git URL...`, and enter:
```text
https://github.com/InfiniteFightingGhost/Raptor.git?path=/Raptor
```

## Quickstart

Embed Raptor in C# by registering FFI modules and compiling scripts:

```csharp
using Raptor;
using Raptor.StdLib;

// 1. Initialize engine and register standard FFI modules
using var engine = new ScriptEngine();
var table = new FFIHostTable();
table.RegisterModule(typeof(RaptorMath));
table.RegisterModule(typeof(RaptorPeripherals));
engine.RegisterHostTable(table);

// 2. Compile high-level RaptorScript into an optimized VM chunk
VMChunk chunk = engine.CompileRaptorScript(@"
    var radius = 5.0;
    var area = math.pi() * math.pow(radius, 2.0);
    peri.print(area);
");

// 3. Execute with zero GC allocations
ExecutionResult result = engine.Execute(chunk);
```

## Scripting Pipeline

Raptor includes a compiler, CLI toolchain, source-mapping error translator, and VM interpreter:

```text
  RaptorScript (.rapt)
     │
     ├──> [Compiler] ──────> Raptor Assembly (.rasm) ──> [Assembler & Verifier] ──> Bytecode (.rbc)
     │                                                                                 │
     └──> [Source Map] ───────────────────────────────────────────────────────────┐    │
                                                                                  ▼    ▼
  [Error Translator] <───────────────────────────── Runtime Error (IP) <── [Virtual Machine]
```

### 1. High-Level RaptorScript (`.rapt`)
RaptorScript syntax:
```javascript
// script.rapt
var result = 8 | 4 ^ 2 & 10 == 5 << 1 && 3 || 9;
peri.print(result);

for(var i = 0; i < 10; i++) {
    peri.print(i);
}
```

#### Compiled Output (Raptor Assembly - `.rasm`)
Conditional branch translation example:

```javascript
// RaptorScript (.rapt)
var x = 10;
if (x < 20) {
    peri.print(x);
}
```

Translates directly to:

```assembly
; Raptor Assembly (.rasm)
LOADC r1 10.0            ; Load x (10) into register r1
LT 1 r1 20.0             ; Compare r1 < 20.0 (expected true, skip JUMP if met)
JUMP logic_end           ; Jump past body if comparison is false
CALL peri.print() r1     ; Call FFI print with register r1
logic_end:               ; End of branch
HALT                     ; Stop VM execution
```

### 2. Live Reloading (`ScriptWatcher`)
The thread-safe `ScriptWatcher` monitors script files on disk and automatically recompiles and swaps the execution `VMChunk` on the fly, updating state without halting the execution thread.

### 3. Source Mapping & Diagnostics
When a runtime exception occurs, Raptor uses compiler-generated source maps to translate the execution Instruction Pointer (IP) offset back to the exact line number and source snippet of the original high-level `.rapt` file.

### 4. Auto-Generated Editor Autocomplete
The FFI system automatically generates autocomplete JSON files (`-api.json`) listing all registered host methods, descriptions, signatures, and constants, enabling integration with editor extensions and IDEs.

## Architectural Comparison

| Feature / Metric | MoonSharp | NLua | Jint | LuaJIT (Native Ref)* | Raptor VM |
| :--- | :--- | :--- | :--- | :--- | :--- |
| Language | Lua 5.2 | Lua 5.4 | JavaScript (ES6+) | Lua 5.1 | RaptorScript / Assembly |
| Runtime Environment | Pure C# (Managed) | C# Bindings + Native C | Pure C# (Managed) | Native C / Assembly | Pure C# (Unsafe/Managed) |
| Instruction Architecture | Register-based VM | Register-based VM | AST Interpreter / VM | Register-based VM | Register-based VM |
| Execution Performance | 10.5× slower than Raptor | 1.42× slower than Raptor | 23.3× slower than Raptor | ~100–150 MIPS (No JIT, external ref) | ≈950 MIPS (1.05 ns / VM instruction) |
| Garbage Collector (GC) pressure | High (Tables / Closures) | Low (High on P/Invoke FFI) | High (AST / Heap Objects) | None (Native C Heap) | Zero managed allocations on the hot path |
| FFI Call Overhead | ~274 ns per call | ~510 ns per call | ~411 ns per call | Low (~10–20 ns in Native C, external ref) | ~15 ns per call (same harness); ~5.5 ns direct-bound |
| AOT / IL2CPP Compatibility | Excellent | Complex (Requires native libs) | Excellent | Restricted (W^X on iOS/Consoles) | Full (.NET native support) |
| Memory Locality | Managed heap objects | Medium (C-structs) | Managed heap objects | High (C-structs) | High (GCHandle-pinned registers) |

> **Note**: The MoonSharp, NLua, and Jint columns come from a single `Raptor.Benchmarks` comparison run on .NET 10.0.1 dated **2026-09-27** (`build/Raptor.Benchmarks/BenchmarkDotNet.Artifacts.prev-223929/results/`), measured on the same machine at a reported 1.09 GHz. They were **not re-measured** for the 2026-11-29 run; speed multiples are Fibonacci (n=30) wall-clock ratios and call costs are mean ÷ 10,000 calls. Unlike general-purpose script engines that manage dynamic table objects and metatables on the heap, Raptor restricts registers to 64-bit doubles to achieve zero-GC execution in hot game loops. The reflection FFI fallback (arity ≥ 5) does allocate — see Benchmarks below.
>
> **\*LuaJIT Note**: LuaJIT is included as an external native C reference. While LuaJIT's Trace JIT compiler generates raw machine code for pure math loops in C environments, its JIT mode is restricted on iOS and console platforms due to OS W^X security policies.

## Performance & Benchmarks

Everything below is read from the artifacts in `Raptor-runs/2026-11-29/focused/` unless a row explicitly says otherwise.

**Environment.** AMD Ryzen 7 260 (Zen 4, 8C/16T), 16 logical CPUs, .NET 10.0.1, Arch Linux, BenchmarkDotNet 0.15.8, job `RaptorJob(IterationCount=15, LaunchCount=3, WarmupCount=5)`. **Boost was enabled and the process was restricted to a fixed core** (`taskset -c 4`) — the clock was *not* pinned and frequency scaling was *not* disabled. `scaling_governor` reads `powersave`, but the driver is `amd-pstate-epp` with `energy_performance_preference=performance` and `boost=1`; the core held **≈4.7–4.9 GHz under load** (per-run medians 4.72–4.79 GHz, highest sample 4.87 GHz, from the per-run `freq-samples.txt`).

**Protocol.** One uninterrupted session, five runs back-to-back, with no suspend and no throttle event (`throttled=no` in every `meta.txt`). These numbers are **not comparable** to the earlier 1.09 GHz artifact set (`build/Raptor.Benchmarks/BenchmarkDotNet.Artifacts.prev-223929`, 2026-09-27). The base→opt A/B was **replicated twice** and is reported as the median of the two rounds; the HEAD absolute table is a **single pass**.

### HEAD absolute — `20a0da0`

| Benchmark | Mean | Notes |
| :--- | ---: | :--- |
| `HotPath.RunFast_Fibonacci` | 429.14 μs | linear Fibonacci loop |
| `HotPath.RunFast_Physics` | 188.25 μs | |
| `HotPath.RunFast_MonteCarlo` | 1.812 ms | |
| `HotPath.RunFast_Ecs` | 23.51 μs | |
| `OperandEncoding.RegisterOperands` | 316.20 μs | |
| `OperandEncoding.ConstantOperands` | 423.60 μs | |
| `OperandEncoding.MixedOperands` | 366.80 μs | |
| `CallStack.CallStack_Depth_10` | 885.86 μs | 10,000 × depth-10 recursion |
| `CallStack.CallStack_Depth_30` | 2.430 ms | 10,000 × depth-30 recursion |
| `CallStack.Ffi_TypedWrapper` | 72.93 μs | 10k calls → 7.3 ns / call |
| `CallStack.Ffi_DirectBind` | 59.45 μs | 10k calls → 5.9 ns / call |
| `CallStack.Ffi_DirectOverhead` | 55.01 μs | 10k calls → 5.5 ns / call |
| `CallStack.Ffi_InternalCall` | 84.00 μs | 10k calls → 8.4 ns / call |
| `FfiArities.FfiCallByArity(Arity=0)` | 59.74 μs | 10k calls → 6.0 ns / call |
| `FfiArities.FfiCallByArity(Arity=1)` | 61.53 μs | 10k calls → 6.2 ns / call |
| `FfiArities.FfiCallByArity(Arity=8)` | 1.161 ms | 10k calls → 116 ns / call |
| `Throughput.Fibonacci_Legacy` | 1.05 ns / instr | |
| `Throughput.Fibonacci_Fused` | 1.24 ns / instr | |
| `FusedBranch.Loop_LegacyCompareJump` | 327.00 μs | |
| `FusedBranch.Loop_FusedBranch` | 335.50 μs | |

Each FFI row is a 10,000-call program, so "ns / call" is mean ÷ 10,000 and includes the `CALL` dispatch and the `FOR` loop increment, not just the host-side invoke. Every row allocates 0 B except `FfiCallByArity(Arity=8)`, which takes the reflection fallback (2,160,000 B per 10k calls).

### Instruction throughput

`ThroughputBenchmark` measures a linear Fibonacci loop at a fixed, asserted VM-instruction count, so BDN's mean is nanoseconds per *dispatched VM instruction* (`head-absolute.md`). The conversion is the one documented in the benchmark:

```text
VM MIPS = 1000 / Mean(ns)   →   1000 / 1.05 ns = ≈952 MIPS
```

At the 4.79 GHz median sample that is ≈5.0 cycles per dispatched instruction. Two caveats keep this honest: it is a **single pass** on one core, and this VM is memory-layout sensitive ([details](docs/benchmarks.md#memory-layout-sensitivity)), so ±15% between process launches is normal. The figure is a per-core single-thread number, not a system aggregate.

### base → opt — `d631e3c` → `6df28ec`

Median of two rounds from `comparison.md`; negative = opt faster. This A/B is the **combined** fusion + PC-in-register + base-pointer work, *not* Phase 2 alone.

| Suite | Benchmark | Median Δ |
| :--- | :--- | ---: |
| HotPath | Fibonacci | **−28.94%** |
| HotPath | Physics | **−27.35%** |
| HotPath | MonteCarlo | **−9.41%** |
| HotPath | Ecs | **−7.60%** |
| OperandEncoding | RegisterOperands | **−21.82%** |
| OperandEncoding | ConstantOperands | **−14.75%** |
| OperandEncoding | MixedOperands | **−13.98%** |
| CallStack | Depth_10 | **−13.19%** |
| CallStack | Depth_30 | **−12.23%** |
| CallStack | Ffi_TypedWrapper | **−19.10%** |
| CallStack | Ffi_DirectBind | **−12.85%** |
| CallStack | Ffi_InternalCall | **−12.38%** |
| FfiArities | Arity=0 | −7.21% |
| FfiArities | Arity=1 | −7.34% |
| FfiArities | Arity=8 | −7.92% |

Every row above exceeded the combined BenchmarkDotNet `Error` of both variants in **both** rounds. `Ffi_Fallback` (−0.34%; −3.67% then +2.99%) and `FfiArities` at arity 2–6 did not reproduce and are not claims. `FusedBranch` and `Throughput` do not exist at base `d631e3c`, so they have no base→opt delta.

### Fused branch

Fusing the compare and the jump removes one dispatch per loop iteration: **299,996 → 249,998 VM instructions (−16.7%)** for the same loop, asserted at setup by `ThroughputBenchmark.AssertInstructionCount` via `VirtualMachine.RunProfile`.

That is an instruction-count reduction, not a wall-clock win. At HEAD the fused loop is 335.5 μs against 327.0 μs for the compare+jump loop — **+2.6%, inside the combined error**, on a ~330 μs loop — and fused throughput is 1.24 ns/instr against 1.05 ns/instr. The wall-clock win only appeared on the older 2026-09-27 build (634.7 μs → 508.8 μs there); do not carry that number forward.

### Not re-measured at HEAD

These suites were outside the 2026-11-29 filter. The values are the **2026-09-27** artifacts (1.09 GHz) and are shown only so they are dated rather than silently current:

| Workload | Time | Artifact |
| :--- | ---: | :--- |
| `Gameplay_EcsUpdate` (1,000 entities) | 33.36 μs | `GameplayBenchmark` |
| `Gameplay_GridPathfinding` (16×16 BFS) | 20.99 μs | `GameplayBenchmark` |
| `Gameplay_DialogueTree` (10,000 evals) | 116.04 μs | `GameplayBenchmark` |
| `Gameplay_InventorySort` (100 items) | 77.03 μs | `GameplayBenchmark` |
| `Benchmark_RayTracerSingleFrame` (32×32) | 11.00 μs | `VmBenchmarks` |

The allocation column in `head-absolute.md` is the other thing worth reading twice: `CallStack.Ffi_Fallback` allocates 1.44 MB per 10k calls and `FfiCallByArity` at arity ≥ 5 allocates 1.44–2.16 MB per 10k calls, because those paths go through reflection. Zero-allocation claims apply to the interpreter hot loop and to FFI arity 0–4.

There is no current instruction-latency table: the last measured per-opcode costs are from July 2026 and disagree with the September artifacts (FISR ~3.4× faster, `SUB` ~65% slower over that interval), and no 2026-11-29 run repeated them. See [the dated baseline](docs/benchmarks.md#version-baseline-history) instead of treating old opcode latencies as current.

## Architectural Features

### Pinned Register File
The 256-register file is heap-allocated and pinned via `GCHandle` at VM initialization, giving the interpreter a stable raw pointer for the entire VM lifetime:
```csharp
private readonly double[] _registers = new double[256];
// ...
_regHandle = GCHandle.Alloc(_registers, GCHandleType.Pinned);
_regPtr = (double*)_regHandle.AddrOfPinnedObject();
```
This avoids per-frame GC allocations and bypasses array bounds checks in the interpreter loop.

### Fused Loop Control (`FOR` Super-Instruction)
Compiles loop increments, comparisons, and branches into a single two-word `FOR` super-instruction, halving loop-control dispatches (four instructions to two).

### GCHandle Pinning
Bypasses array boundary checks in the interpreter loop by pinning managed bytecode, constants, heap, and register arrays via `GCHandle.Alloc(..., Pinned)` at initialization for direct pointer indexing throughout execution.

## Embedded Raytracer

A double-precision 3D raytracer implemented in assembly, rendering a camera viewport orbiting a reflective sphere. A 32×32 single frame measured 11.00 μs (2026-09-27 artifact, not re-measured at HEAD).

![Orbit Animation](https://raw.githubusercontent.com/InfiniteFightingGhost/Raptor/main/orbit.gif)

## CLI Reference

Raptor includes a CLI toolchain (`Raptor.Cli`) for compiling and running scripts.

### Create a Script
Creates a new `.rapt` script file with a starter template:
```bash
dotnet run -c Release --project Raptor.Cli -- new script.rapt
```
Options:
- `-f | --force`: Overwrites target `.rapt` file if it exists.

### Run a Script
Compiles, verifies, and runs a RaptorScript (`.rapt`) file:
```bash
dotnet run -c Release --project Raptor.Cli -- run script.rapt
```
Options:
- `--no-build`: Runs a pre-compiled `.rbc` file directly from `build/`.
- `-a | --omit-assembly`: Omits generating the intermediate `.rasm` assembly file.

### Build a Script
Compiles code to assembly (`.rasm`) and binary bytecode (`.rbc`), generating `-api.json` metadata:
```bash
dotnet run -c Release --project Raptor.Cli -- build script.rapt
```
Options:
- `-a | --omit-assembly`: Omits intermediate `.rasm` file.
- `-p | --print-ast`: Prints compiled AST to console.

### Browse Documentation
Opens documentation reference in browser:
```bash
dotnet run -c Release --project Raptor.Cli -- docs
```

## Documentation & Project Structure

Documentation and example workloads:

### Core Architecture & Specifications
- [Core Architecture & Calling Conventions](https://github.com/InfiniteFightingGhost/Raptor/blob/main/docs/architecture.md): Calling conventions, sliding windows, and instruction bit-packing.
- [Instruction Set Architecture (ISA) Reference](https://github.com/InfiniteFightingGhost/Raptor/blob/main/docs/isa.md): Complete instruction table detailing operational codes and syntax.
- [Assembler Pipeline & Constant Pool](https://github.com/InfiniteFightingGhost/Raptor/blob/main/docs/assembler.md): Constant pool deduplication and two-pass assembly process.
- [Heap Memory Management & Custom Allocator](https://github.com/InfiniteFightingGhost/Raptor/blob/main/docs/memory.md): Free list allocator details, neighbor coalescing, and safety bounds.
- [Performance & Hardware-Level Optimizations](https://github.com/InfiniteFightingGhost/Raptor/blob/main/docs/optimizations.md): Pointer pinning, cache locality, and register unions.
- [Performance & Benchmark Baselines](https://github.com/InfiniteFightingGhost/Raptor/blob/main/docs/benchmarks.md): Baseline history and regression testing instructions.

### Example Workloads
- [Recursive & Linear Fibonacci](https://github.com/InfiniteFightingGhost/Raptor/blob/main/examples/fibonacci.md): Analysis of recursion depth limits and flat arithmetic loops.
- [Monte Carlo Pi Approximation](https://github.com/InfiniteFightingGhost/Raptor/blob/main/examples/monte_carlo.md): 4x loop unrolling optimization producing a 25.6% speedup.
- [Perceptron Machine Learning Model](https://github.com/InfiniteFightingGhost/Raptor/blob/main/examples/perceptron.md): Model training illustrating weight updates and FFI calling.
- [3D Raytracer Visual Render](https://github.com/InfiniteFightingGhost/Raptor/blob/main/examples/raytracer.md): Raytracer camera parameters, mathematical formulas, and PPM output formatting.

### Directory Structure
```text
Raptor/
├── .github/                  # CI/CD workflows, release automation, and issue templates
├── docs/                     # Architectural & specification documents (ISA, memory, pipeline)
├── examples/                 # Example workloads (raytracer, fibonacci, monte carlo, perceptron)
├── Raptor/                   # Core VM, Compiler, and FFI engine (Unity & .NET compatible)
│   ├── Attributes/           # FFI metadata attributes ([RaptorModule], [RaptorMethod], etc.)
│   ├── Compiler/             # Lexer, Parser, AST nodes, and RaptorScript bytecode compiler
│   ├── StdLib/               # Built-in native FFI modules (RaptorMath, RaptorPeripherals)
│   ├── ScriptEngine.cs       # High-level host embedding entry point
│   ├── VirtualMachine.cs     # Ultra-fast hot interpreter dispatch loop & opcode logic
│   ├── BytecodeVerifier.cs   # Bytecode safety validator & stack/register boundary verifier
│   ├── FFIHostTable.cs       # High-speed method reflection & zero-overhead invocation host table
│   ├── Assembler.cs          # Two-pass assembly parser, instruction encoder & constant pool
│   ├── Disassembler.cs       # Bytecode disassembler & instruction decoder
│   ├── ScriptWatcher.cs      # Thread-safe filesystem hot-reloader
│   ├── RaptorBinary.cs       # .rbc binary serialization and header verification engine
│   ├── VMState.cs            # CPU cache-friendly VM execution state struct
│   └── package.json          # Unity Package Manager (UPM) manifest & asmdef integration
├── Raptor.Cli/               # Spectre.Console CLI toolchain
│   ├── NewCommand.cs         # Scaffolds a new .rapt script with starter template
│   ├── BuildCommand.cs       # Compiles .rapt -> .rasm / .rbc & exports editor API metadata
│   ├── RunCommand.cs         # Compiles & executes scripts directly from terminal
│   └── DocsCommand.cs        # Opens documentation reference in browser
├── Raptor.Benchmarks/        # BenchmarkDotNet performance benchmark suite
└── Raptor.Tests/             # Unit and integration test suites
    ├── VMIntegrationTests.cs # Full end-to-end VM script execution tests
    ├── BytecodeVerifierTests.cs # Safety, invalid opcode & boundary verification tests
    └── FfiReflectionTests.cs # FFI method registration & call overhead tests
```

## Built-In Standard Library

Raptor includes core FFI modules exposed natively to RaptorScript:
- `math`: In `RaptorMath.cs` (contains `Sin`, `Cos`, `Tan`, `Pow`, `Sqrt`, `Min`, `Max`, `Abs`, `Floor`, `Ceiling`, `Atan2`, `Clamp`, `Pi`).
- `peri`: In `RaptorPeripherals.cs` (contains `Print`).

Modules register via reflection using custom attributes (`[RaptorModule]`, `[RaptorMethod]`, `[RaptorDescription]`, `[RaptorParam]`, `[RaptorPure]`).

## Roadmap

- [X] **Gas Budgeting & Instruction Limits**: Instruction counter guard to bound script execution time on hot threads.
- [x] **Rust-Style Diagnostic Errors**: Source spans with inline code snippets and fix hints.
- [ ] **Standard Library Expansion**: Native 2D/3D vector math structs (`vec2`, `vec3`), string operations, and fixed-capacity lists in the FFI host table.
- [ ] **RaptorPure Handling**: Sandboxed execution preventing host side-effects or external mutations.
- [ ] *RaptorConst Handling*: Dev specified constants handled at raptor script compile time.
- [ ] *RaptorGas Handling*: Custom ffi host call gas used amount(default is 1).
- [ ] *Raptor CLI REPL*: Ability to test out quick scripts in the console.(Work in progress)
- [ ] *Compiler optimization*: Add brains to the raptor script compiler.
- [ ] **IDE Language Server Support**: LSP server for real-time diagnostics, `-api.json` auto-complete, and syntax highlighting.
## Community & Support

- Ask questions and share ideas on [GitHub Discussions](https://github.com/InfiniteFightingGhost/Raptor/discussions).
- Report bugs or request features using [Issue Templates](https://github.com/InfiniteFightingGhost/Raptor/issues/new/choose).
- Report security issues via the [Security Policy](https://github.com/InfiniteFightingGhost/Raptor/blob/main/SECURITY.md).

## License
Raptor is released under the [MIT License](https://github.com/InfiniteFightingGhost/Raptor/blob/main/LICENSE).
