using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BuzzGUI.Interfaces;

namespace PedalBench
{
    // ── Factory: a separate floating, resizable window (Core §26.2). ──────────
    [MachineGUIFactoryDecl(PreferWindowedGUI = true, IsGUIResizable = true)]
    public class PedalBenchGuiFactory : IMachineGUIFactory
    {
        public IMachineGUI CreateGUI(IMachineGUIHost host) => new PedalBenchGui();
    }

    // ── The window. Owns the run clock and the transport. ─────────────────────
    public class PedalBenchGui : UserControl, IMachineGUI
    {
        enum Phase { Idle, Warmup, Measure, Done, Aborted }

        IMachine? _iMachine;
        PedalBenchMachine? _machine;
        readonly DispatcherTimer _timer;
        readonly Stopwatch _clock = new();

        Phase _phase = Phase.Idle;
        double _measStartSec;                       // elapsed when the measure window opened
        int _gc0Base, _gc1Base, _gc2Base;
        Dictionary<IMachine, (long perf, long samp)> _perfBase = new();

        // UI elements we update live.
        TextBlock _status = null!, _live = null!, _binaryLabel = null!;
        TextBox _results = null!, _runLabel = null!, _notes = null!;
        Button _startBtn = null!, _stopBtn = null!, _resetBtn = null!;
        ComboBox _binaryOverride = null!;

        public IMachine Machine
        {
            get => _iMachine!;
            set
            {
                _iMachine = value;
                _machine = value?.ManagedMachine as PedalBenchMachine;
                if (_machine != null)
                {
                    if (_runLabel != null) _runLabel.Text = _machine.PersistedRunLabel;
                    if (_notes != null) _notes.Text = _machine.PersistedNotes;
                    RefreshBinaryLabel();
                }
            }
        }

        public PedalBenchGui()
        {
            Width = 460;
            MinWidth = 360;
            BuildUi();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _timer.Tick += (_, __) => OnTick();
            _timer.Start();
            Unloaded += (_, __) => _timer.Stop();
        }

        // ──────────────────────────────────────────────────────────────────────
        //  UI construction (no XAML — Core §26.3 programmatic pattern).
        // ──────────────────────────────────────────────────────────────────────
        void BuildUi()
        {
            var root = new StackPanel { Margin = new Thickness(10) };

            root.Children.Add(new TextBlock
            {
                Text = "Pedal Bench — A/B run harness",
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                Margin = new Thickness(0, 0, 0, 6)
            });

            _binaryLabel = new TextBlock { Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap };
            root.Children.Add(_binaryLabel);

            // Run # + binary override row.
            var idRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            idRow.Children.Add(new TextBlock { Text = "Run #", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
            _runLabel = new TextBox { Width = 50, Text = "" };
            _runLabel.TextChanged += (_, __) => { if (_machine != null) _machine.PersistedRunLabel = _runLabel.Text; };
            idRow.Children.Add(_runLabel);
            idRow.Children.Add(new TextBlock { Text = "Binary", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 4, 0) });
            _binaryOverride = new ComboBox { Width = 70 };
            _binaryOverride.Items.Add("auto");
            _binaryOverride.Items.Add("A");
            _binaryOverride.Items.Add("B");
            _binaryOverride.SelectedIndex = 0;
            idRow.Children.Add(_binaryOverride);
            root.Children.Add(idRow);

            // Big status + live readout.
            _status = new TextBlock { FontSize = 20, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 2, 0, 2) };
            root.Children.Add(_status);
            _live = new TextBlock { Foreground = Brushes.Gray, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
            root.Children.Add(_live);

            // Buttons.
            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            _startBtn = new Button { Content = "Start run", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
            _startBtn.Click += (_, __) => StartRun();
            _stopBtn = new Button { Content = "Stop", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0), IsEnabled = false };
            _stopBtn.Click += (_, __) => StopRun(Phase.Aborted, "stopped by operator");
            _resetBtn = new Button { Content = "Reset", Padding = new Thickness(10, 4, 10, 4) };
            _resetBtn.Click += (_, __) => ResetIdle();
            btnRow.Children.Add(_startBtn);
            btnRow.Children.Add(_stopBtn);
            btnRow.Children.Add(_resetBtn);
            root.Children.Add(btnRow);

            // Results — read-only, selectable, monospace (paste into the matrix).
            root.Children.Add(new TextBlock { Text = "Result (select & copy):", FontWeight = FontWeights.SemiBold });
            _results = new TextBox
            {
                IsReadOnly = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Height = 200,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                AcceptsReturn = true,
                Margin = new Thickness(0, 2, 0, 6),
                Text = "Set the constants per the protocol pre-flight, load the same song,\r\nthen Start run. T-clk / Pkg degC come from HWiNFO (external)."
            };
            root.Children.Add(_results);

            // Notes — free text, persisted with the song.
            root.Children.Add(new TextBlock { Text = "Notes (saved with song):", FontWeight = FontWeights.SemiBold });
            _notes = new TextBox { TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Height = 44, Margin = new Thickness(0, 2, 0, 0) };
            _notes.TextChanged += (_, __) => { if (_machine != null) _machine.PersistedNotes = _notes.Text; };
            root.Children.Add(_notes);

            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };

            SetStatus("Idle");
            _live.Text = "";
        }

        // ──────────────────────────────────────────────────────────────────────
        //  Transport helpers.
        // ──────────────────────────────────────────────────────────────────────
        IBuzz? Buzz => _machine?.Buzz ?? TryGraphBuzz();
        IBuzz? TryGraphBuzz() { try { return _iMachine?.Graph?.Buzz; } catch { return null; } }

        bool SetPlaying(bool on)
        {
            var b = Buzz;
            if (b == null) return false;
            try { b.Playing = on; return true; }
            catch { return false; }
        }

        bool IsPlaying()
        {
            var b = Buzz;
            if (b == null) return false;
            try { return b.Playing; } catch { return false; }
        }

        // ──────────────────────────────────────────────────────────────────────
        //  Run control.
        // ──────────────────────────────────────────────────────────────────────
        void StartRun()
        {
            if (_machine == null) { SetStatus("No machine"); return; }
            if (Buzz == null) { SetStatus("No host"); return; }

            // Fresh counters for the (warmup) phase; measure window resets again at the
            // warmup boundary so reported numbers exclude warmup.
            _machine.ResetWindow();

            if (!SetPlaying(true)) { SetStatus("Could not start transport"); return; }

            _clock.Restart();
            _phase = Phase.Warmup;
            _startBtn.IsEnabled = false;
            _stopBtn.IsEnabled = true;
            _results.Text = "Running…";
            SetStatus("Warmup");
        }

        void EnterMeasure()
        {
            if (_machine == null) return;
            _machine.ResetWindow();                 // window now covers measure phase only
            _measStartSec = _clock.Elapsed.TotalSeconds;
            _gc0Base = GC.CollectionCount(0);
            _gc1Base = GC.CollectionCount(1);
            _gc2Base = GC.CollectionCount(2);
            _perfBase = SnapshotPerf();
            _phase = Phase.Measure;
        }

        void StopRun(Phase finalPhase, string reason)
        {
            SetPlaying(false);
            _clock.Stop();
            _phase = finalPhase;
            _startBtn.IsEnabled = true;
            _stopBtn.IsEnabled = false;

            if (finalPhase == Phase.Aborted && _measStartSec <= 0)
            {
                // Aborted during warmup — nothing to report.
                SetStatus("Aborted");
                _results.Text = "Run aborted during warmup (" + reason + "). No measurement window captured.";
                return;
            }
            BuildResult(finalPhase, reason);
            SetStatus(finalPhase == Phase.Done ? "Done" : "Aborted");
        }

        void ResetIdle()
        {
            if (_phase == Phase.Warmup || _phase == Phase.Measure) SetPlaying(false);
            _clock.Reset();
            _phase = Phase.Idle;
            _measStartSec = 0;
            _startBtn.IsEnabled = true;
            _stopBtn.IsEnabled = false;
            SetStatus("Idle");
            _live.Text = "";
            _results.Text = "Ready.";
        }

        void OnTick()
        {
            RefreshBinaryLabel();

            if (_phase != Phase.Warmup && _phase != Phase.Measure) return;

            double elapsed = _clock.Elapsed.TotalSeconds;
            int runSecs = _machine?.RunSecs ?? 300;
            int warmSecs = _machine?.WarmupSecs ?? 90;

            // Transport stopped out from under us?
            if (!IsPlaying())
            {
                StopRun(Phase.Aborted, "transport stopped early");
                return;
            }

            if (_phase == Phase.Warmup && elapsed >= warmSecs)
                EnterMeasure();

            if (elapsed >= runSecs)
            {
                StopRun(Phase.Done, "completed");
                return;
            }

            // Live display.
            double remain = Math.Max(0, runSecs - elapsed);
            string phaseTxt = _phase == Phase.Warmup ? "Warmup" : "Measuring";
            SetStatus($"{phaseTxt}  {Mmss(elapsed)} / {Mmss(runSecs)}   (-{Mmss(remain)})");

            if (_phase == Phase.Measure && _machine != null)
            {
                long n = _machine.ChunkCount;
                double peak = _machine.PeakPeriodMs;
                double drop = n > 0 ? 100.0 * _machine.OverrunCount / n : 0;
                _live.Text = $"peak {peak:F1} ms   dropout {drop:F2}%   overruns {_machine.OverrunCount}   "
                           + $"baseline {_machine.WindowBudgetMs:F2} ms   chunks {n}";
            }
            else
            {
                _live.Text = "warming up — numbers below the warmup boundary are discarded";
            }
        }

        // ──────────────────────────────────────────────────────────────────────
        //  Per-machine engine perf (Core §35) for Engine Total / Unaccounted.
        // ──────────────────────────────────────────────────────────────────────
        Dictionary<IMachine, (long, long)> SnapshotPerf()
        {
            var d = new Dictionary<IMachine, (long, long)>();
            try
            {
                var song = Buzz?.Song;
                if (song?.Machines == null) return d;
                foreach (var m in song.Machines)
                {
                    if (m == null || ReferenceEquals(m, _iMachine)) continue;   // skip self
                    var (p, s) = ReadPerf(m);
                    d[m] = (p, s);
                }
            }
            catch { }
            return d;
        }

        // performanceDataCurrent is a field on the concrete machine type
        // (ReBuzz.Core.MachineCore), NOT a member of the IMachine interface
        // (PP2 §9.1, Core §35.6). Read it by reflection, fail-closed (Core §40):
        // resolve once, cache the MemberInfos, never throw on the GUI thread.
        System.Reflection.MemberInfo? _pdMember;
        System.Reflection.MemberInfo? _pcMember;   // PerformanceCount on MachinePerformanceData
        System.Reflection.MemberInfo? _scMember;   // SampleCount    on MachinePerformanceData
        bool _perfReflFailed;

        const System.Reflection.BindingFlags PerfFlags =
            System.Reflection.BindingFlags.NonPublic
          | System.Reflection.BindingFlags.Public
          | System.Reflection.BindingFlags.Instance;

        (long perf, long samp) ReadPerf(IMachine m)
        {
            if (_perfReflFailed) return (0, 0);
            try
            {
                if (_pdMember == null)
                {
                    var t = m.GetType();
                    _pdMember = (System.Reflection.MemberInfo?)t.GetProperty("PerformanceDataCurrent", PerfFlags)
                              ?? t.GetField("performanceDataCurrent", PerfFlags);
                    if (_pdMember == null) { _perfReflFailed = true; return (0, 0); }
                }

                object? pd = GetMemberValue(_pdMember, m);
                if (pd == null) return (0, 0);

                if (_pcMember == null)
                {
                    var pt = pd.GetType();
                    _pcMember = (System.Reflection.MemberInfo?)pt.GetProperty("PerformanceCount", PerfFlags)
                              ?? pt.GetField("PerformanceCount", PerfFlags)
                              ?? (System.Reflection.MemberInfo?)pt.GetProperty("performanceCount", PerfFlags)
                              ?? pt.GetField("performanceCount", PerfFlags);
                    _scMember = (System.Reflection.MemberInfo?)pt.GetProperty("SampleCount", PerfFlags)
                              ?? pt.GetField("SampleCount", PerfFlags)
                              ?? (System.Reflection.MemberInfo?)pt.GetProperty("sampleCount", PerfFlags)
                              ?? pt.GetField("sampleCount", PerfFlags);
                    if (_pcMember == null || _scMember == null) { _perfReflFailed = true; return (0, 0); }
                }

                long perf = Convert.ToInt64(GetMemberValue(_pcMember, pd) ?? 0L);
                long samp = Convert.ToInt64(GetMemberValue(_scMember, pd) ?? 0L);
                return (perf, samp);
            }
            catch { _perfReflFailed = true; return (0, 0); }
        }

        static object? GetMemberValue(System.Reflection.MemberInfo mi, object target)
        {
            if (mi is System.Reflection.PropertyInfo pi) return pi.GetValue(target);
            if (mi is System.Reflection.FieldInfo fi) return fi.GetValue(target);
            return null;
        }

        // engineFraction = Σ (dPerf·sr) / (dSamp·QPCfreq)  over all non-self machines (Core §35.1).
        double EngineFractionTotal()
        {
            double sr = _machine?.SampleRate ?? 48000;
            double freq = Stopwatch.Frequency;
            double total = 0;
            try
            {
                var song = Buzz?.Song;
                if (song?.Machines == null) return 0;
                foreach (var m in song.Machines)
                {
                    if (m == null || ReferenceEquals(m, _iMachine)) continue;
                    if (!_perfBase.TryGetValue(m, out var basev)) continue;
                    var (p, s) = ReadPerf(m);
                    long dPerf = p - basev.Item1;
                    long dSamp = s - basev.Item2;
                    if (dSamp > 0 && dPerf > 0)
                        total += (dPerf * sr) / (dSamp * freq);
                }
            }
            catch { }
            return total;
        }

        // ──────────────────────────────────────────────────────────────────────
        //  Result formatting.
        // ──────────────────────────────────────────────────────────────────────
        void BuildResult(Phase finalPhase, string reason)
        {
            if (_machine == null) return;

            double winSec = Math.Max(0.001, _clock.Elapsed.TotalSeconds - _measStartSec);
            long chunks = _machine.ChunkCount;
            double avg = chunks > 0 ? _machine.SumPeriodMs / chunks : 0;
            double peak = _machine.PeakPeriodMs;
            double budget = _machine.WindowBudgetMs;
            double cpuAvg = budget > 0 ? 100.0 * avg / budget : 0;
            double cpuPk = budget > 0 ? 100.0 * peak / budget : 0;
            long overruns = _machine.OverrunCount;
            double dropPct = chunks > 0 ? 100.0 * overruns / chunks : 0;

            double engFrac = EngineFractionTotal();
            double unaccPct = Math.Max(0, Math.Min(100, 100.0 * (1.0 - engFrac)));
            double engTotalMs = engFrac * budget;

            double gc0 = (GC.CollectionCount(0) - _gc0Base) / winSec;
            double gc1 = (GC.CollectionCount(1) - _gc1Base) / winSec;
            double gc2 = (GC.CollectionCount(2) - _gc2Base) / winSec;

            string bin = ResolveBinaryLetter();
            string run = string.IsNullOrWhiteSpace(_runLabel.Text) ? "" : _runLabel.Text.Trim();

            var ci = CultureInfo.InvariantCulture;
            // Matrix row — columns: Run | Binary | T-clk | Pkg | CpuPct avg/pk | PeakOtherMs |
            //                       Dropout % | Spikes | Unaccounted avg | GC Gen0/s | Notes
            // T-clk and Pkg are left blank — read them from HWiNFO and fill by hand.
            string row = string.Format(ci,
                "| {0} | {1} |  |  | {2:F1} / {3:F1} | {4:F1} | {5:F2} | {6} | {7:F1} | {8:F2} |  |",
                run == "" ? " " : run, bin,
                cpuAvg, cpuPk, peak, dropPct, overruns, unaccPct, gc0);

            string status = finalPhase == Phase.Done
                ? $"COMPLETE — {Mmss(_clock.Elapsed.TotalSeconds)} run, {Mmss(winSec)} measured"
                : $"ABORTED ({reason}) — {Mmss(winSec)} measured before stop";

            var sb = new System.Text.StringBuilder();
            sb.AppendLine(status);
            sb.AppendLine($"binary : {(bin == "A" ? "A (reference)" : bin == "B" ? "B (dev)" : "unknown")}   {PedalBenchMachine.ExePath}");
            sb.AppendLine($"sample rate : {_machine.SampleRate} Hz    chunk budget : {budget:F2} ms    chunks : {chunks}");
            sb.AppendLine($"engine : {_machine.ReadEngineConstants()}");
            sb.AppendLine();
            sb.AppendLine("── metrics (measurement window, warmup excluded) ──");
            sb.AppendLine(string.Format(ci, "CpuPct avg / pk : {0:F1} / {1:F1} %", cpuAvg, cpuPk));
            sb.AppendLine(string.Format(ci, "PeakOtherMs     : {0:F1} ms", peak));
            sb.AppendLine(string.Format(ci, "Dropout %       : {0:F2}  ({1} overruns / {2} chunks)", dropPct, overruns, chunks));
            sb.AppendLine(string.Format(ci, "Spikes          : {0}", overruns));
            sb.AppendLine(string.Format(ci, "Unaccounted avg : {0:F1} %   (Engine Total {1:F2} ms)", unaccPct, engTotalMs));
            sb.AppendLine(string.Format(ci, "GC Gen0/s       : {0:F2}   (G1 {1:F2}/s · G2 {2:F2}/s)", gc0, gc1, gc2));
            sb.AppendLine();
            sb.AppendLine("── matrix row (paste; fill T-clk & Pkg from HWiNFO) ──");
            sb.AppendLine(row);

            _results.Text = sb.ToString();
        }

        // ──────────────────────────────────────────────────────────────────────
        //  Binary A/B auto-detect.
        // ──────────────────────────────────────────────────────────────────────
        string ResolveBinaryLetter()
        {
            if (_binaryOverride.SelectedIndex == 1) return "A";
            if (_binaryOverride.SelectedIndex == 2) return "B";
            string p = PedalBenchMachine.ExePath.ToLowerInvariant();
            if (p.Contains("rebuzz-dev")) return "B";
            if (p.Contains("program files") && p.Contains("rebuzz")) return "A";
            return "?";
        }

        void RefreshBinaryLabel()
        {
            if (_binaryLabel == null) return;
            string bin = ResolveBinaryLetter();
            string tag = bin == "A" ? "A — installed reference" : bin == "B" ? "B — dev build" : "unrecognised path";
            _binaryLabel.Text = $"Binary {bin}  ·  {tag}\r\n{PedalBenchMachine.ExePath}";
            _binaryLabel.Foreground = bin == "?" ? Brushes.OrangeRed : Brushes.DarkSlateGray;
        }

        // ──────────────────────────────────────────────────────────────────────
        void SetStatus(string s) { if (_status != null) _status.Text = s; }

        static string Mmss(double sec)
        {
            if (sec < 0) sec = 0;
            int t = (int)Math.Round(sec);
            return $"{t / 60:D1}:{t % 60:D2}";
        }
    }
}
