# Raptor Performance & Benchmark History

This document records official performance baselines for the Raptor VM & Compiler.

## Benchmark Environment Standard

* **Target Framework:** .NET 10.0
* **Reference Hardware:** AMD Ryzen 7 (Zen 4 Architecture) / Linux x64
* **Compiler Configuration:** Release Mode (`-c Release`), `<Optimize>true</Optimize>`, `<PublishAot>true</PublishAot>`

### Memory-Layout Sensitivity

Raptor's hot loop is sensitive to **where its pinned arrays land in memory** (`_instructions`,
`_registers`, `_constants` and the heap). The identical Fibonacci loop has been measured anywhere
from ~330 μs to ~440 μs across otherwise identical processes, and a single optimization has flipped
between +30% and -18% depending only on the host program's allocation order. `perf stat` shows this
tracks `ls_bad_status2.stli_other` (4K aliasing / false store-to-load dependencies) and front-end
stall cycles, which vary by 50-90x between layouts.

Practical rules when benchmarking:

* Never trust a single run. Measure the same code across several process launches (ASLR reshuffles
  the heap each time) and compare distributions, not one number.
* Lock the CPU clock and disable boost first, or frequency scaling dominates the noise:

  ```bash
  sudo cpupower frequency-set -g performance
  echo 0 | sudo tee /sys/devices/system/cpu/cpufreq/boost
  ```

* BenchmarkDotNet's mean and a min-of-batches harness can disagree by ~30% on this VM. Report both,
  or pin to a single core.
* Treat differences under ~5% as noise unless the run was clock-locked.

The 2026-11-29 baseline below is the exception: `cpupower` and `/sys/.../boost` need root, so those
runs are **boost-enabled on a fixed core** instead. Only compare numbers recorded under the same
clock protocol; never mix them with the clock-locked figures.

The long-term fix is to place `_instructions`, `_registers` and `_constants` in a single pinned
arena at controlled 4K offsets, so their cache sets can never collide.

## Version Baseline History

> Baselines are append-only and dated. A number is only "current" if it carries the most recent
> date below; older entries are history.

### 2026-11-29 — boost-enabled Zen 4, HEAD `20a0da0`

Raw artifacts: `Raptor-runs/2026-11-29/focused/` (`RESULTS.md`, `comparison.md`,
`head-absolute.md`, per-run `meta.txt` / `freq-samples.txt`).

| Detail | Value |
|---|---|
| CPU | AMD Ryzen 7 260 (Zen 4, 8C/16T), 16 logical CPUs |
| Runtime | .NET 10.0.1, BenchmarkDotNet 0.15.8, Arch Linux |
| Job | `RaptorJob(IterationCount=15, LaunchCount=3, WarmupCount=5)` |
| Clock | **boost enabled** (`boost=1`), governor string `powersave`, `amd-pstate-epp` EPP=`performance` |
| Affinity | fixed core, `taskset -c 4` — *not* pinned, *not* clock-locked |
| Observed freq | ≈4.7–4.9 GHz under load; per-run medians 4.72–4.79 GHz, max sample 4.87 GHz |
| Throttling | none marked; `throttled=no` in all five runs. Six sub-3.5 GHz samples occurred in total (two in `opt-r1`: 2.312 and 2.311 GHz), but never two consecutively (`max_consecutive_low_samples=1` in every run) |

These numbers are **not comparable** to the 1.09 GHz artifact sets below.

#### Throughput

`ThroughputBenchmark` normalises to dispatched VM instructions, so
`MIPS = 1000 / Mean(ns)`:

| Variant | ns / VM instruction | Implied MIPS |
|---|---:|---:|
| `Fibonacci_Legacy` | 1.05 | ≈952 |
| `Fibonacci_Fused` | 1.24 | ≈806 |

At a 4.79 GHz median sample this is ≈5.0 cycles per dispatched instruction. Single pass on one
core; a per-core single-thread figure, not a system aggregate.

#### Hot paths (HEAD)

| Benchmark | Mean | Error |
|---|---:|---:|
| `HotPath.RunFast_Fibonacci` | 429.14 μs | 1.152 μs |
| `HotPath.RunFast_Physics` | 188.25 μs | 1.565 μs |
| `HotPath.RunFast_MonteCarlo` | 1.812 ms | 23.568 μs |
| `HotPath.RunFast_Ecs` | 23.51 μs | 192.00 ns |
| `OperandEncoding.RegisterOperands` | 316.20 μs | 4.800 μs |
| `OperandEncoding.ConstantOperands` | 423.60 μs | 5.040 μs |
| `OperandEncoding.MixedOperands` | 366.80 μs | 1.100 μs |
| `FusedBranch.Loop_LegacyCompareJump` | 327.00 μs | 8.840 μs |
| `FusedBranch.Loop_FusedBranch` | 335.50 μs | 3.270 μs |
| `CallStack.CallStack_Depth_10` | 885.86 μs | 9.218 μs |
| `CallStack.CallStack_Depth_30` | 2.430 ms | 23.600 μs |
| `CallStack.Ffi_DirectOverhead` | 55.01 μs | 1.145 μs |
| `CallStack.Ffi_DirectBind` | 59.45 μs | 1.022 μs |
| `CallStack.Ffi_TypedWrapper` | 72.93 μs | 1.018 μs |
| `CallStack.Ffi_InternalCall` | 84.00 μs | 720.00 ns |
| `FfiArities.FfiCallByArity(Arity=0)` | 59.74 μs | 175.00 ns |
| `FfiArities.FfiCallByArity(Arity=1)` | 61.53 μs | 215.00 ns |
| `FfiArities.FfiCallByArity(Arity=8)` | 1.161 ms | 35.572 μs |

FFI programs run 10,000 calls, so `Ffi_DirectOverhead` is ≈5.5 ns per call including `CALL` dispatch
and loop increment. Arity ≥ 5 takes the reflection fallback and allocates (1.44–2.16 MB per 10k
calls); arity 0–4 is allocation-free.

#### base `d631e3c` → opt `6df28ec`

Median of two rounds; negative = opt faster. Covers the combined fusion + PC-in-register +
base-pointer work, not Phase 2 alone.

| Suite | Benchmark | Median Δ | R1 | R2 |
|---|---|---:|---:|---:|
| HotPath | Fibonacci | −28.94% | −28.92% | −28.96% |
| HotPath | Physics | −27.35% | −26.65% | −28.06% |
| HotPath | MonteCarlo | −9.41% | −9.36% | −9.46% |
| HotPath | Ecs | −7.60% | −8.49% | −6.70% |
| OperandEncoding | RegisterOperands | −21.82% | −21.85% | −21.79% |
| OperandEncoding | ConstantOperands | −14.75% | −15.11% | −14.39% |
| OperandEncoding | MixedOperands | −13.98% | −14.50% | −13.46% |
| CallStack | Depth_10 | −13.19% | −16.23% | −10.16% |
| CallStack | Depth_30 | −12.23% | −11.97% | −12.50% |
| CallStack | Ffi_TypedWrapper | −19.10% | −18.66% | −19.54% |
| CallStack | Ffi_DirectBind | −12.85% | −13.01% | −12.69% |
| CallStack | Ffi_InternalCall | −12.38% | −12.86% | −11.91% |
| FfiArities | Arity=0 | −7.21% | −7.80% | −6.62% |
| FfiArities | Arity=1 | −7.34% | −5.89% | −8.79% |
| FfiArities | Arity=8 | −7.92% | −8.83% | −7.01% |

`CallStack.Ffi_Fallback` (−0.34%) and `FfiArities` arity 2–6 did not reproduce across rounds and are
not claims. `FusedBranch` and `Throughput` do not exist at base, so they have no A/B delta.

#### Fusion

−16.7% dispatched instructions (299,996 → 249,998, asserted by
`ThroughputBenchmark.AssertInstructionCount`). **No wall-clock win at HEAD:** 335.5 μs fused vs
327.0 μs compare+jump (+2.6%, inside the combined error) on a ≈330 μs loop.

### 2026-09-27 — 1.09 GHz artifacts (`Artifacts.prev-223929`)

All rows below report `AMD Ryzen 7 260 … 1.09GHz`. Superseded by 2026-11-29 for every suite that was
re-run; retained because these are the only sources for the competitor comparisons, the gameplay
workloads, and per-opcode latency. Not comparable to the boost-enabled 2026-11-29 numbers.

#### Opcode latency (derived)

Marginal cost per opcode, computed from `InstructionLatencyBenchmark` as
`(Mean_op − Mean_baseline) / 50,000` where `Benchmark_Baseline` is 196.0 μs for the same loop with
the opcode removed:

| Instruction | Latency (ns) | Notes |
| :--- | ---: | :--- |
| LOADC | 0.61 ns | Constant pool register load |
| SQRT | 0.71 ns | Hardware-accelerated square root |
| MOVE | 0.81 ns | Register-to-register copy |
| ADD | 1.46 ns | Double-precision addition |
| SUB | 1.52 ns | Double-precision subtraction |
| MUL | 1.61 ns | Double-precision multiplication |
| FISR | 1.66 ns | Fast Inverse Square Root |
| DIV | 1.83 ns | Double-precision division |
| JUMP | 2.14 ns | PC offset branch |
| RAND | 2.81 ns | Bit-shifted Xorshift32 PRNG |

These replace the 2026-07-20 figures, which are ~3.4× worse for `FISR` and ~39% lower for `SUB`;
treat any earlier opcode latency as historical only. No 2026-11-29 run repeated this benchmark.

#### Competitors

Fibonacci is n=30; FFI programs dispatch 10,000 calls. FFI ratios are the BenchmarkDotNet `Ratio`
column from each report (baseline = the Raptor figure in that same report); Fibonacci ratios use a
single Raptor reference of 476.8 ns.

| Engine | Fibonacci | FFI per call | Fib ratio | FFI ratio |
| :--- | ---: | ---: | ---: | ---: |
| Raptor | 456.2–476.8 ns | 14.6–14.9 ns | 1.00 | 1.00 |
| MoonSharp | 5,015.8 ns | 273.9 ns | 10.5× | 18.41× |
| NLua | 675.2 ns | 510.0 ns | 1.42× | 34.90× |
| Jint | 11,109.6 ns | 411.5 ns | 23.3× | 27.59× |

#### Gameplay workloads

| Workload | Execution Time | Specification |
| :--- | ---: | :--- |
| `Gameplay_EcsUpdate` | 33.36 μs | `px`, `py` updated from velocities for 1,000 entities |
| `Gameplay_GridPathfinding` | 20.99 μs | Wavefront path search on a 16×16 grid |
| `Gameplay_DialogueTree` | 116.04 μs | Nested quest state & gold conditions, 10,000 evaluations |
| `Gameplay_InventorySort` | 77.03 μs | Selection sort of 100 loot items by rarity |
| `Benchmark_RayTracerSingleFrame` | 11.00 μs | 32×32 raytracer frame (`VmBenchmarks`) |

### v1.0.0-alpha (2026-07-20)

> Historical. Superseded by 2026-09-27 for opcode latency and gameplay, and by 2026-11-29 for
> throughput and hot paths. Kept for archaeology only.

#### 1. Instruction Opcode Latency

| Instruction | Latency (ns) | Notes / Details |
| :--- | :--- | :--- |
| LOADC | 0.89 ns | Constant pool register load |
| SUB | 0.92 ns | Double-precision subtraction |
| MOVE | 1.10 ns | Register-to-register copy |
| MUL | 1.27 ns | Double-precision multiplication |
| DIV | 1.45 ns | Double-precision division |
| SQRT | 1.50 ns | Hardware-accelerated square root |
| ADD | 1.52 ns | Double-precision addition |
| JUMP | 1.53 ns | PC offset branch |
| RAND | 2.43 ns | Bit-shifted Xorshift32 PRNG |
| FISR | 5.68 ns | Fast Inverse Square Root |

#### 2. High-Frequency Gameplay Workloads

Superseded — see the 2026-09-27 gameplay table above.

#### 3. Host FFI Call Overhead

| FFI Mechanism | Overhead (ns) | Notes |
| :--- | ---: | :--- |
| Direct Host FFI Call | 4.70 ns | Direct method invocation via sliding register window pointer |
| Typed FFI Wrapper | < 5.00 ns | Reflected attribute method call overhead |

Superseded by the 2026-11-29 absolute table (5.5 ns direct, 7.3 ns typed, both including `CALL`
dispatch and loop increment).

## Running Local Regression Tests

### Run Fast Benchmark Suite

Run PR validation suite (~1-2 min):
```bash
dotnet run --configuration Release --project Raptor.Benchmarks -- --fast
```

### Compare Against Baseline

Run head-to-head branch comparison:
```bash
# Save results on feature branch
dotnet run -c Release --project Raptor.Benchmarks -- --fast > feature_bench.txt

# Switch to main branch to run baseline
git checkout main
dotnet run -c Release --project Raptor.Benchmarks -- --fast > main_bench.txt
```
