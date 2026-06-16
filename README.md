# Pedal Bench

A one-button A/B benchmark harness for ReBuzz. It exists to make the
`ReBuzz_AB_Comparison_Protocol.md` workflow mechanical: drop it in the song,
press **Start run**, and 5 minutes later it hands you a row ready to paste into
the comparison matrix.

It is a deliberately stripped-down sibling of Pedal Profiler2. PP2 is a live,
multi-panel inspector for *diagnosing* host overhead. Pedal Bench reuses PP2's
measurement *definitions* (chunk budget, `PeakOtherMs`, overruns, Engine Total
/ Unaccounted, GC Gen0 rate) but throws away the drill-down: no per-machine
selector, no sweep, no spike list. One run, one result block.

## What it does

1. **Starts the song and stops it at exactly the run length.** Press *Start
   run*; it sets `IBuzz.Playing = true`, runs the run clock off a `Stopwatch`,
   and at the configured `Run Secs` (default 300 = 5:00) sets
   `IBuzz.Playing = false`. The auto-stop is checked every 50 ms, so it lands
   within a frame of the target.
2. **Reports the matrix values.** When the run finishes it freezes a result
   block containing the per-column numbers and a pre-formatted matrix row you
   can select and copy straight into the protocol's results table.

It is a **control machine** (`void Work()` — Core §2): ticked first each audio
chunk, zero audio output, negligible overhead. Setting it as part of the song
does not meaningfully perturb the measurement (PP2 §11).

## Warmup is excluded automatically

The protocol calls for 90 s of warmup then 3:30 of steady-state measurement.
Pedal Bench honours this: `Warmup Secs` (default 90) is run but **discarded** —
the reported numbers cover only the post-warmup window. The total run is still
`Run Secs`; the measured window is `Run Secs − Warmup Secs`.

## The numbers, and how to read them

| Matrix column      | Source in Pedal Bench |
|--------------------|-----------------------|
| CpuPct avg / pk    | `100 × period / budget`, averaged and peak over the window. Sits near 100% when healthy — this is buffer-cycle utilisation, **not** CPU headroom (PP2 §3). The peak is the useful half. |
| PeakOtherMs        | Worst single-chunk wall time in the window (PP2 §3). |
| Dropout %          | `overruns / chunks`. An *overrun* is any chunk whose wall time exceeds `Overrun Pct` of the window baseline (default 150%). This is the no-cooldown deadline-miss rate PP2 §6.4 says to trust for *rate* (the recorded-spike interval stats are not). |
| Spikes             | Same overrun count, as an absolute number. |
| Unaccounted avg    | `100 × (1 − Σ engine-fraction)` across all other machines, where engine-fraction is read from each machine's `PerformanceDataCurrent` (Core §35.1). Host overhead shows up here; >90% is the chunking-architecture signature (PP2 §4). |
| GC Gen0/s          | `ΔGC.CollectionCount(0) / window-seconds` (PP2 §7). G1/G2 rates are shown too. |
| T-clk GHz, Pkg °C  | **External — left blank.** These come from HWiNFO; fill them in by hand. A managed machine can't read P-core clock or package temp. |

The result block also auto-detects the **binary (A/B)** from the running
`ReBuzz.exe` path (`…\Program Files\ReBuzz\` → A; `…\ReBuzz-dev\` → B; override
in the dropdown if your paths differ), and captures the protocol's "recorded
constants" — multithreading, GC mode, priority profile, sub-tick resolution,
fill-thread state — by reading `EngineSettings` (Core §36), so you don't have
to note them by hand.

> A caveat worth knowing: with `AudioBufferFillThread` ON (1827+), the measured
> chunk period is the fill-chunk cadence and jitters ~15–20% (Core §41). The
> baseline and overrun threshold absorb this, but if you want the cleanest
> budget read, the protocol's note about turning the fill thread off applies
> here too.

## Parameters (rack)

- **Run Secs** — total run length. Default 300.
- **Warmup Secs** — excluded from the report. Default 90.
- **Overrun Pct** — deadline-miss threshold as a percent of baseline. Default 150.

They're saved with the song, so a benchmarking song reproduces the same run
shape every time. The Run # and Notes fields in the window are also persisted
(via `MachineState`, Core §39).

## Using it with the protocol

1. Do the pre-flight in `ReBuzz_AB_Comparison_Protocol.md` (lock power, thermal,
   background apps, Process Lasso, ASIO settings; load the same song in both
   binaries). Add a Pedal Bench to the song.
2. Launch the binary under test **from Explorer**, not VS (no debugger).
3. Open Pedal Bench's window, set Run # / Binary, press **Start run**, leave it.
4. At 5:00 it stops and shows the row. Paste it into the matrix; fill T-clk and
   Pkg from HWiNFO.
5. Interleave A, B, A, B, A, B as the protocol prescribes; compare medians.

If a run is disturbed (Windows Update, a notification, thermal throttle), or you
press Stop early, the result is labelled **ABORTED** with the reason — discard
it and re-run, per the protocol's "when to abandon the run".

## Build & deploy

Standard project conventions (Build §1–§2, §6):

- `net10.0-windows`, `UseWPF`, no `.pdb`/`.deps.json`, `NoWarn=MSB3277`.
- `AssemblyName = Pedal Bench.NET` (the `.NET` suffix routes it to the managed
  loader; shows as "Pedal Bench" in the browser).
- Post-build deploys the `.dll` to `C:\Program Files\ReBuzz\Gear\Generators\`
  (control machines live in the Generators tab). Adjust the HintPaths and the
  deploy path in the `.csproj` if ReBuzz is installed elsewhere.

Build on the ReBuzz machine (the references point at the installed
`BuzzGUI.Interfaces.dll` / `BuzzGUI.Common.dll`). Close ReBuzz before rebuilding
so the deploy copy isn't blocked by the open DLL handle.

## Files

- `PedalBench.cs` — the control machine: audio-thread metrics, parameters,
  `MachineState`, `EngineSettings` reader.
- `PedalBenchGui.cs` — the floating window: run controller (transport +
  5-minute clock), engine-perf snapshotting, result formatting.
- `PedalBench.NET.csproj` — build + deploy.
