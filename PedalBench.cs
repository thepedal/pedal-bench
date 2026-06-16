using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using Buzz.MachineInterface;        // IBuzzMachine, IBuzzMachineHost, MachineDecl, ParameterDecl, WorkModes
using BuzzGUI.Interfaces;           // IMachine, IBuzz, reached via host.Machine.Graph.Buzz

namespace PedalBench
{
    // ──────────────────────────────────────────────────────────────────────────
    //  Pedal Bench — a stripped-down A/B benchmark harness.
    //
    //  A *control* machine (void Work() — Core §2). It is ticked first, every
    //  audio chunk, before all generators/effects. On the audio thread it does
    //  one Stopwatch read per chunk and maintains a tiny set of counters (chunk
    //  count, summed period, peak period, deadline-miss / "overrun" count). The
    //  window GUI (PedalBenchGui.cs) owns the run clock and the transport: it
    //  starts playback, lets the run warm up, measures, and stops at exactly the
    //  configured run length, then formats the result for the A/B comparison
    //  matrix.
    //
    //  Distinct from Pedal Profiler2: PP2 is a live multi-panel inspector. This
    //  is a one-button "run 5 minutes, give me the row to paste" tool. It reuses
    //  PP2's measurement *definitions* (chunk budget, PeakOtherMs, overruns,
    //  Engine Total / Unaccounted, GC Gen0 rate — PP2 §§3,4,6,7; Core §§34,35)
    //  without any of the per-machine drill-down.
    // ──────────────────────────────────────────────────────────────────────────
    [MachineDecl(Name = "Pedal Bench", ShortName = "Bench", Author = "thepedal",
                 MaxTracks = 0, InputCount = 0, OutputCount = 0)]
    public class PedalBenchMachine : IBuzzMachine
    {
        readonly IBuzzMachineHost host;
        IBuzz? _buzz;

        // ── Rack parameters (persisted with the song by ReBuzz; Core §39.3). ──
        // These define the run shape so a saved song reproduces the protocol exactly.
        [ParameterDecl(Name = "Run Secs", MinValue = 10, MaxValue = 3600, DefValue = 300,
            Description = "Total run length in seconds. The protocol default is 300 (5:00).")]
        public int RunSecs { get; set; } = 300;

        [ParameterDecl(Name = "Warmup Secs", MinValue = 0, MaxValue = 600, DefValue = 90,
            Description = "Warmup excluded from the reported window. Protocol default 90 (1:30). Metrics cover Run minus Warmup.")]
        public int WarmupSecs { get; set; } = 90;

        [ParameterDecl(Name = "Overrun Pct", MinValue = 110, MaxValue = 400, DefValue = 150,
            Description = "A chunk counts as an overrun (deadline miss) when its wall time exceeds this percent of the window baseline. PP2 uses 150.")]
        public int OverrunPct { get; set; } = 150;

        // ── Audio-thread metric state ────────────────────────────────────────
        // Times are stored as long microseconds so Interlocked / CAS works without
        // a volatile-double (which C# lacks). GUI reads via the accessors below.
        long _chunks;          // Interlocked
        long _overruns;        // Interlocked
        long _sumPeriodUs;     // Interlocked.Add
        long _peakPeriodUs;    // CAS max
        long _windowBudgetUs;  // snapshot of the baseline at window reset
        double _baselineMs;    // EMA of chunk period (audio thread writes, GUI live-reads)
        long _prevTs;          // previous Stopwatch timestamp
        volatile bool _resetReq;

        static readonly double TickToMs = 1000.0 / Stopwatch.Frequency;

        public PedalBenchMachine(IBuzzMachineHost host)
        {
            this.host = host;
        }

        // ── Control machine: void Work() (Core §2). Runs once per ≤256-sample ──
        // chunk (Core §34.1). Keep it allocation-free and exception-free.
        public void Work()
        {
            try
            {
                long now = Stopwatch.GetTimestamp();

                if (_resetReq)
                {
                    // Begin a fresh measurement window. Drop this chunk's period
                    // (it spans the warmup→measure boundary and would be huge).
                    Interlocked.Exchange(ref _chunks, 0);
                    Interlocked.Exchange(ref _overruns, 0);
                    Interlocked.Exchange(ref _sumPeriodUs, 0);
                    Interlocked.Exchange(ref _peakPeriodUs, 0);
                    double b = _baselineMs > 0 ? _baselineMs : 5.33;   // 256/48k fallback
                    Interlocked.Exchange(ref _windowBudgetUs, (long)(b * 1000.0));
                    _prevTs = now;
                    _resetReq = false;
                    return;
                }

                if (_prevTs == 0) { _prevTs = now; return; }   // first call after load

                double periodMs = (now - _prevTs) * TickToMs;
                _prevTs = now;

                // EMA baseline (Core §34 chunk cadence). Seed on first real period.
                if (_baselineMs <= 0) _baselineMs = periodMs;
                else _baselineMs = _baselineMs * 0.99 + periodMs * 0.01;

                long periodUs = (long)(periodMs * 1000.0);
                Interlocked.Increment(ref _chunks);
                Interlocked.Add(ref _sumPeriodUs, periodUs);

                // CAS max for the peak.
                long oldPeak;
                do { oldPeak = Interlocked.Read(ref _peakPeriodUs); }
                while (periodUs > oldPeak &&
                       Interlocked.CompareExchange(ref _peakPeriodUs, periodUs, oldPeak) != oldPeak);

                // Overrun = deadline miss (PP2 §6.4: count every >threshold-baseline
                // chunk, no cooldown — this is the rate to trust).
                double budgetMs = _windowBudgetUs > 0 ? _windowBudgetUs / 1000.0 : _baselineMs;
                double thresh = budgetMs * (OverrunPct / 100.0);
                if (periodMs > thresh) Interlocked.Increment(ref _overruns);
            }
            catch { /* never break audio on a measurement glitch */ }
        }

        /// <summary>Called by the GUI (UI thread) to start a fresh measurement window.</summary>
        public void ResetWindow() => _resetReq = true;

        // ── Read-only accessors for the GUI (cheap, lock-free) ───────────────
        public long   ChunkCount    => Interlocked.Read(ref _chunks);
        public long   OverrunCount  => Interlocked.Read(ref _overruns);
        public double SumPeriodMs   => Interlocked.Read(ref _sumPeriodUs) / 1000.0;
        public double PeakPeriodMs  => Interlocked.Read(ref _peakPeriodUs) / 1000.0;
        public double WindowBudgetMs=> Interlocked.Read(ref _windowBudgetUs) / 1000.0;
        public double LiveBaselineMs=> _baselineMs;

        public int SampleRate
        {
            get { try { return host?.MasterInfo?.SamplesPerSec ?? 48000; } catch { return 48000; } }
        }

        /// <summary>IBuzz for the GUI's transport control. Resolved lazily.</summary>
        public IBuzz? Buzz
        {
            get
            {
                if (_buzz != null) return _buzz;
                try { _buzz = host?.Machine?.Graph?.Buzz; } catch { _buzz = null; }
                return _buzz;
            }
        }

        // ── EngineSettings snapshot (Core §36) — the protocol's "recorded ──
        // constants" (threads, GC mode, priority, sub-tick, fill thread). Read
        // fail-closed (Core §40) so it never throws on the GUI thread.
        FieldInfo? _engSetFi;
        bool _engResolveFailed;

        public string ReadEngineConstants()
        {
            if (_engResolveFailed) return "engine settings unavailable";
            var buzz = Buzz;
            if (buzz == null) return "engine settings unavailable";
            try
            {
                if (_engSetFi == null)
                {
                    _engSetFi = buzz.GetType().GetField("engineSettings",
                        BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (_engSetFi == null) { _engResolveFailed = true; return "engine settings unavailable"; }
                }
                object? es = _engSetFi.GetValue(buzz);
                if (es == null) return "engine settings unavailable";

                string Get(string n)
                {
                    try
                    {
                        var p = es.GetType().GetProperty(n);
                        var v = p?.GetValue(es);
                        return v?.ToString() ?? "?";
                    }
                    catch { return "?"; }
                }

                return $"MT={Get("Multithreading")}  GC.LowLatency={Get("LowLatencyGC")}  "
                     + $"Priority={Get("PriorityProfile")}  SubTick={Get("SubTickResolution")}  "
                     + $"FillThread={Get("AudioBufferFillThread")}  ProcMuted={Get("ProcessMutedMachines")}";
            }
            catch { _engResolveFailed = true; return "engine settings unavailable"; }
        }

        /// <summary>Path of the running ReBuzz.exe — lets the harness auto-label A vs B.</summary>
        public static string ExePath
        {
            get { try { return Process.GetCurrentProcess().MainModule?.FileName ?? ""; } catch { return ""; } }
        }

        // ── MachineState (Core §39): persist the operator's last-typed Run #/Notes ──
        // and binary label override across save/load. Magic "PBN1".
        const uint MAGIC = 0x314E4250u;   // "PBN1"
        const byte VERSION = 1;
        public string PersistedRunLabel = "";
        public string PersistedNotes = "";

        public byte[] MachineState
        {
            get
            {
                try
                {
                    using var ms = new MemoryStream();
                    using var bw = new BinaryWriter(ms);
                    bw.Write(MAGIC);
                    bw.Write(VERSION);
                    WriteStr(bw, PersistedRunLabel);
                    WriteStr(bw, PersistedNotes);
                    return ms.ToArray();
                }
                catch { return Array.Empty<byte>(); }
            }
            set
            {
                if (value == null || value.Length < 5) return;
                try
                {
                    using var ms = new MemoryStream(value);
                    using var br = new BinaryReader(ms);
                    if (br.ReadUInt32() != MAGIC) return;
                    if (br.ReadByte() != VERSION) return;
                    PersistedRunLabel = ReadStr(br);
                    PersistedNotes = ReadStr(br);
                }
                catch { /* corrupt — start fresh */ }
            }
        }

        static void WriteStr(BinaryWriter bw, string s)
        {
            var b = System.Text.Encoding.UTF8.GetBytes(s ?? "");
            bw.Write((ushort)Math.Min(b.Length, ushort.MaxValue));
            bw.Write(b, 0, Math.Min(b.Length, ushort.MaxValue));
        }

        static string ReadStr(BinaryReader br)
        {
            int n = br.ReadUInt16();
            var b = br.ReadBytes(n);
            return System.Text.Encoding.UTF8.GetString(b);
        }
    }
}
