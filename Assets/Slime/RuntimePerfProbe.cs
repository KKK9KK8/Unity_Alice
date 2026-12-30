using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Slime
{
    /// <summary>
    /// Stages measured by <see cref="RuntimePerfProbe"/>. Keep Count last.
    /// FixedUpdate-driven stages are reported per fixed step (sum / fixedSteps).
    /// </summary>
    public enum PerfStage
    {
        FixedTotal = 0,
        Simulate,
        SurfaceTotal,
        Render,
        Allocate,
        Splat,
        Blur,
        MarchingCubes,
        Cca,
        Control,
        Bubbles,
        GpuSubmit,
        Count,
    }

    /// <summary>
    /// Release-build performance probe.
    /// Uses FrameTimingManager for per-frame CPU/GPU timings and Stopwatch for stage timings,
    /// so it works in a NON-development build without the Profiler window attached.
    ///
    /// Enable from the command line:
    ///   Slime.exe -perfprobe [-perf-game] [-perf-uncap] [-perf-frames=600] [-perf-warmup=60] [-perf-out=D:/path]
    /// Use -perf-game to keep gameplay scenery and corrosion. The CSV includes warmup frames.
    /// Add -perf-orbit to orbit the player and vary camera distance once over the capture.
    /// With -perf-game, -perf-actions exercises jump, split and gather over at least 8 seconds.
    /// Formatting and summaries run after capture unless -perf-summary=N requests live summaries.
    /// </summary>
    public class RuntimePerfProbe : MonoBehaviour
    {
        public static bool Capturing { get; private set; }
        internal static float OrbitPhase { get; private set; } = -1f;
        internal static bool SkipGameplay => HasArg("-perfprobe") && !HasArg("-perf-game");

        private const int StageCount = (int)PerfStage.Count;
        private const float BudgetMs = 3.33f;

        private static readonly string[] StageNames = Enum.GetNames(typeof(PerfStage));
        private static readonly long[] Acc = new long[StageCount];
        private static readonly long[] Stamp = new long[StageCount];
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static int _steps;
        private static readonly string[] ModeNames = Enum.GetNames(typeof(Slime_PBF.RenderMode));
        private static Slime_PBF.RenderMode _mode;

        private struct Sample
        {
            public float Time, FrameMs, Cpu, CpuMain, CpuRender, PresentWait, Gpu;
            public int Steps;
            public Slime_PBF.RenderMode Mode;
        }

        private readonly FrameTiming[] _timings = new FrameTiming[1];
        private ulong _lastTimestamp;
        private Sample[] _samples;
        private float[] _stageMs;

        private int _frame;
        private int _warmup;
        private int _totalFrames;
        private int _summaryEvery;
        private string _csvPath;
        private StreamWriter _writer;
        private bool _finished;
        private bool _orbit;
        private int _renderedFrame = -2;
        private Slime_PBF _player;
        private Rigidbody _body;
        private int _action;
        private float _startedAt;
        private bool _jumped, _split;

        #region Static sampling API

        /// <summary>Call once at the top of each fixed step.</summary>
        public static void BeginFixedStep(Slime_PBF.RenderMode activeMode)
        {
            if (!Capturing) return;
            _mode = activeMode;
            _steps++;
        }

        public static void Begin(PerfStage stage)
        {
            if (!Capturing) return;
            Stamp[(int)stage] = Stopwatch.GetTimestamp();
        }

        public static void End(PerfStage stage)
        {
            if (!Capturing) return;

            int i = (int)stage;
            long start = Stamp[i];
            if (start == 0) return; // unbalanced End, ignore

            Stamp[i] = 0;
            Acc[i] += Stopwatch.GetTimestamp() - start;
        }

        #endregion

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            // Opt-in only: no cost and no side effects in a normal player run.
            if (!HasArg("-perfprobe")) return;

            var go = new GameObject("[RuntimePerfProbe]") { hideFlags = HideFlags.DontSave };
            DontDestroyOnLoad(go);
            go.AddComponent<RuntimePerfProbe>();
        }

        private void Awake()
        {
            DontDestroyOnLoad(gameObject);

            _warmup = Mathf.Max(0, GetIntArg("-perf-warmup", 60));
            _totalFrames = Mathf.Max(1, GetIntArg("-perf-frames", 600));
            _summaryEvery = Mathf.Max(0, GetIntArg("-perf-summary", 0));
            _orbit = HasArg("-perf-orbit");
            if (!SkipGameplay && HasArg("-perf-actions"))
            {
                _player = FindFirstObjectByType<Slime_PBF>();
                if (_player) _body = _player.trans.GetComponent<Rigidbody>();
            }

            string dir = GetStringArg("-perf-out");
            if (string.IsNullOrEmpty(dir)) dir = Application.persistentDataPath;
            Directory.CreateDirectory(dir);
            _csvPath = Path.Combine(dir, "perfprobe_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", Inv) + ".csv");

            _samples = new Sample[_totalFrames];
            _stageMs = new float[checked(_totalFrames * StageCount)];

            Application.runInBackground = true;
            if (HasArg("-perf-uncap"))
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = -1;
            }

            _writer = new StreamWriter(_csvPath, false, new UTF8Encoding(false)) { AutoFlush = false };

            string settings = "frames=" + _totalFrames + "  warmup=" + _warmup +
                              "  targetFrameRate=" + Application.targetFrameRate +
                              "  vSync=" + QualitySettings.vSyncCount +
                              "  resolution=" + Screen.width + "x" + Screen.height +
                              "  graphics=" + SystemInfo.graphicsDeviceType +
                              "  frameTiming=" + FrameTimingManager.IsFeatureEnabled() +
                              "  gameplay=" + !SkipGameplay + "  orbit=" + _orbit +
                              "  actions=" + (_player != null) +
                              "  quality=" + QualitySettings.names[QualitySettings.GetQualityLevel()] +
                              "  summaryEvery=" + _summaryEvery;
            _writer.WriteLine("# RuntimePerfProbe  " + settings + "  stopwatchFreq=" + Stopwatch.Frequency +
                              "  msPerTick=" + MsPerTick.ToString("F6", Inv));
            _writer.Write("frame,time,frameMs,fixedSteps,cpuFrameTime,cpuMainThread,cpuRenderThread,cpuPresentWait,gpuFrameTime");
            for (int i = 0; i < StageCount; i++)
            {
                _writer.Write(',');
                _writer.Write(StageNames[i]);
            }
            _writer.Write(",renderMode");
            _writer.WriteLine();

            Capturing = true;
            RenderPipelineManager.endCameraRendering += CameraRendered;
            Debug.Log("[PerfProbe] capturing " + settings + " -> " + _csvPath);
        }

        private void CameraRendered(ScriptableRenderContext context, Camera camera)
        {
            if (camera.cameraType == CameraType.Game) _renderedFrame = Time.frameCount;
        }

        private void ExercisePlayer()
        {
            if (_frame == _warmup) _startedAt = Time.time;
            float t = Time.time - _startedAt;
            if (_action == 0 && t >= .3f)
            {
                _jumped = _player.TryJump(4f);
                if (_jumped) _body.linearVelocity = Vector3.up * 4f;
                _action++;
            }
            else if (_action == 1 && t >= 2f)
            {
                _split = _player.TrySplit(Vector3.right, .2f);
                _action++;
            }
            else if (_action == 2 && t >= 5f)
            {
                _player.RequestGather();
                _action++;
            }
        }

        private static float ValidMs(double ms) => ms > 0 && ms <= float.MaxValue ? (float)ms : -1f;

        private void LateUpdate()
        {
            if (!Capturing || _finished) return;

            if (_player && _body && _frame >= _warmup && _action < 3) ExercisePlayer();
            // A minimized player can tick with no camera work and report thousands of fake FPS.
            bool rendered = _renderedFrame == Time.frameCount - 1;
            FrameTimingManager.CaptureFrameTimings();
            uint got = FrameTimingManager.GetLatestTimings(1, _timings);

            // Unity can return the same delayed timing twice. A zero timestamp cannot identify a frame.
            FrameTiming timing = _timings[0];
            bool fresh = rendered && got > 0 && timing.frameStartTimestamp != 0 &&
                         timing.frameStartTimestamp != _lastTimestamp;
            if (fresh) _lastTimestamp = timing.frameStartTimestamp;
            _samples[_frame] = new Sample
            {
                Time = Time.realtimeSinceStartup,
                FrameMs = rendered ? ValidMs(Time.unscaledDeltaTime * 1000f) : -1f,
                Steps = _steps,
                Mode = _mode,
                Cpu = fresh ? ValidMs(timing.cpuFrameTime) : -1f,
                CpuMain = fresh ? (float)timing.cpuMainThreadFrameTime : -1f,
                CpuRender = fresh ? (float)timing.cpuRenderThreadFrameTime : -1f,
                PresentWait = fresh ? (float)timing.cpuMainThreadPresentWaitTime : -1f,
                Gpu = fresh ? ValidMs(timing.gpuFrameTime) : -1f
            };
            double scale = _steps > 0 ? MsPerTick / _steps : 0;
            for (int i = 0; i < StageCount; i++)
                _stageMs[_frame * StageCount + i] = (float)(Acc[i] * scale);

            Array.Clear(Acc, 0, StageCount);
            Array.Clear(Stamp, 0, StageCount);
            _steps = 0;
            _frame++;
            if (_orbit) OrbitPhase = Mathf.Clamp01((_frame - _warmup) / (float)Mathf.Max(1, _totalFrames - _warmup));

            if (_frame >= _totalFrames) Finish();
            else if (_summaryEvery > 0 && _frame % _summaryEvery == 0) LogSummary(false);
        }

        private void OnApplicationQuit()
        {
            Finish();
        }

        private void OnDestroy()
        {
            Finish();
            Capturing = false;
        }

        private void Finish()
        {
            if (_finished) return;
            _finished = true;
            Capturing = false;
            RenderPipelineManager.endCameraRendering -= CameraRendered;
            OrbitPhase = -1f;

            if (_player)
                Debug.Log($"[PerfProbe] jump={_jumped} split={_split} gatherRequested={_action == 3} " +
                          $"finalGroups={_player.ComponentCount} controlled={_player.ControlledParticleCount}");
            LogSummary(true);

            if (_writer != null)
            {
                using (_writer)
                {
                    var row = new StringBuilder(512);
                    for (int f = 0; f < _frame; f++)
                    {
                        Sample s = _samples[f];
                        row.Clear().Append(f).Append(',').Append(s.Time.ToString("F3", Inv))
                            .Append(',').Append(s.FrameMs.ToString("F6", Inv)).Append(',').Append(s.Steps)
                            .Append(',').Append(s.Cpu.ToString("F6", Inv)).Append(',').Append(s.CpuMain.ToString("F6", Inv))
                            .Append(',').Append(s.CpuRender.ToString("F6", Inv)).Append(',').Append(s.PresentWait.ToString("F6", Inv))
                            .Append(',').Append(s.Gpu.ToString("F6", Inv));
                        for (int i = 0; i < StageCount; i++)
                            row.Append(',').Append(_stageMs[f * StageCount + i].ToString("F4", Inv));
                        _writer.WriteLine(row.Append(',').Append(ModeNames[(int)s.Mode]).ToString());
                    }
                }
            }

            Debug.Log("[PerfProbe] done, " + _frame + " frames written to " + _csvPath);

            Application.Quit();
        }

        private void LogSummary(bool final)
        {
            if (_frame <= _warmup)
            {
                if (final) Debug.LogWarning("[PerfProbe] No samples after warmup.");
                return;
            }

            var sb = new StringBuilder(1024);
            var scratch = new float[_frame - _warmup];
            sb.Append("[PerfProbe] ").Append(final ? "FINAL" : "partial").Append(" @frame ").Append(_frame)
                .Append("  samples=").Append(scratch.Length)
                .Append("  resolution=").Append(Screen.width).Append('x').Append(Screen.height).Append('\n');
            sb.Append("  frameMs        ").Append(Stats(scratch, f => _samples[f].FrameMs, true)).Append('\n');
            sb.Append("  cpuFrameTime   ").Append(Stats(scratch, f => _samples[f].Cpu)).Append('\n');
            sb.Append("  gpuFrameTime   ").Append(Stats(scratch, f => _samples[f].Gpu)).Append('\n');

            // Use the same FrameTiming for both sides of the budget comparison.
            // Keep the all-frame lines too: a missing GPU value can hide a CPU stall.
            sb.Append("  pairedCpu      ").Append(Stats(scratch,
                f => _samples[f].Gpu > 0 ? _samples[f].Cpu : -1f, true)).Append('\n');
            sb.Append("  pairedGpu      ").Append(Stats(scratch,
                f => _samples[f].Cpu > 0 ? _samples[f].Gpu : -1f)).Append('\n');

            // Fixed-step stages last, they are the actionable numbers.
            for (int i = 0; i < StageCount; i++)
            {
                string stats = Stats(scratch, f => _samples[f].Steps > 0 ? _stageMs[f * StageCount + i] : -1f, stage: true);
                if (stats != null) sb.Append("  ").Append(StageNames[i].PadRight(14)).Append(' ').Append(stats).Append('\n');
            }

            Debug.Log(sb.ToString());
        }

        private string Stats(float[] sorted, Func<int, float> read, bool fps = false, bool stage = false)
        {
            int n = 0, over = 0;
            double sum = 0;
            for (int f = _warmup; f < _frame; f++)
            {
                float value = read(f);
                if (value < 0) continue;
                sorted[n++] = value;
                sum += value;
                if (value > BudgetMs) over++;
            }
            if (n == 0) return stage ? null : "n/a  missing=" + sorted.Length;
            Array.Sort(sorted, 0, n);

            float avg = (float)(sum / n);
            float median = sorted[n / 2];
            float p90 = sorted[Mathf.CeilToInt(n * 0.9f) - 1];
            float p99 = sorted[Mathf.CeilToInt(n * 0.99f) - 1];
            float max = sorted[n - 1];

            return "avg " + avg.ToString("F3", Inv) +
                   "  med " + median.ToString("F3", Inv) +
                   "  p90 " + p90.ToString("F3", Inv) +
                   "  p99 " + p99.ToString("F3", Inv) +
                   "  max " + max.ToString("F4", Inv) +
                   (stage ? "" : "  over3.33=" + over + "/" + n + "  missing=" + (sorted.Length - n)) +
                   (fps ? "  fps=" + (1000.0 / avg).ToString("F1", Inv) : "");
        }

        #region Command line

        private static bool HasArg(string name)
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string GetStringArg(string name)
        {
            var args = Environment.GetCommandLineArgs();
            string prefix = name + "=";
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return args[i].Substring(prefix.Length);

                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    string next = args[i + 1];
                    if (!string.IsNullOrEmpty(next) && next[0] != '-') return next;
                }
            }

            return null;
        }

        private static int GetIntArg(string name, int fallback)
        {
            string raw = GetStringArg(name);
            return int.TryParse(raw, NumberStyles.Integer, Inv, out int value) ? value : fallback;
        }

        #endregion
    }
}
