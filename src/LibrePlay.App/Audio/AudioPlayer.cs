using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.MediaProperties;
using WinRT;

namespace LibrePlay.App.Audio
{
    /// <summary>How incoming PCM is buffered before playback. Two genuinely different use cases:</summary>
    public enum AudioStrategy
    {
        /// <summary>Real-time mirroring: minimal standing latency; when more than a small target
        /// is queued, the OLDEST is dropped so playback hugs the live edge (video does the same
        /// via present-latest). Loss-tolerant, latency-critical.</summary>
        LiveEdge,

        /// <summary>Buffered media (AirPlay-video /play): NOTHING is ever trimmed — depth is
        /// desirable and continuity is king. If the ring is physically full the NEWEST samples
        /// wait (the reader is paced by video and can't run far ahead). Latency-tolerant,
        /// loss-critical.</summary>
        Buffered,
    }

    /// <summary>
    /// Plays 16-bit stereo 44.1kHz PCM through a WinRT AudioGraph — managed, no extra native
    /// dependency. Incoming PCM is buffered in a ring and pulled by the graph's frame-input node
    /// each quantum, converting int16 → float. The buffering strategy is switchable per use case:
    /// LiveEdge for mirroring, Buffered for URL playback (see <see cref="AudioStrategy"/>).
    /// </summary>
    public sealed class AudioPlayer : IDisposable
    {
        [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private unsafe interface IMemoryBufferByteAccess { void GetBuffer(out byte* buffer, out uint capacity); }

        private const int SampleRate = 44100;
        private const int Channels = 2;

        private AudioGraph _graph;
        private AudioFrameInputNode _input;
        // 4s capacity: LiveEdge only ever uses ~120ms of it, but Buffered (URL playback) wants
        // real depth to ride out network jitter in the source stream. The buffering behaviour
        // itself lives in the platform-free, unit-tested AirPlay.Utils.PcmRing.
        private readonly AirPlay.Utils.PcmRing _ring = new(SampleRate * Channels * 4);
        public bool Available { get; private set; }
        public string InitError { get; private set; }
        public long QuantaServed { get; private set; }
        public string LastQuantumError { get; private set; }

        // Cap on standing buffered audio in LiveEdge mode. The ring originally only dropped when
        // physically full (~1s), so after the initial burst it sat ~1s deep and every sound played
        // ~1s late. Mirroring is real-time, so we keep the buffer shallow (like present-latest for
        // video). Overridable via LIBREPLAY_AUDIO_MS; default 120ms (a couple of ELD frames of slack).
        private static readonly int _maxBufferedSamples = ResolveMaxBuffered();
        private static int ResolveMaxBuffered()
        {
            int ms = 120;
            var s = Environment.GetEnvironmentVariable("LIBREPLAY_AUDIO_MS");
            if (s != null && int.TryParse(s, out var v) && v >= 10 && v <= 1000) ms = v;
            return (int)((long)SampleRate * Channels * ms / 1000);
        }

        /// <summary>Currently buffered audio, in milliseconds (diagnostics).</summary>
        public double BufferedMs => _ring.Count * 1000.0 / (SampleRate * Channels);

        private volatile AudioStrategy _strategy = AudioStrategy.LiveEdge;
        public AudioStrategy Strategy => _strategy;

        /// <summary>Paused: quanta are filled with silence WITHOUT consuming the ring, so buffered
        /// URL audio holds its position across pause/resume instead of draining away.</summary>
        public volatile bool Hold;

        /// <summary>Switch buffering strategy (mirroring ↔ URL playback). Clears any queued PCM so
        /// stale audio from the previous mode never plays into the new one.</summary>
        public void SetStrategy(AudioStrategy strategy)
        {
            if (_strategy == strategy) return;
            _strategy = strategy;
            _ring.LiveEdgeLimit = strategy == AudioStrategy.LiveEdge ? _maxBufferedSamples : 0;
            Hold = false;      // a strategy change is always a fresh start — never begin muted
            Reset();
            Log.Info($"audio strategy -> {strategy}");
        }

        public AudioPlayer()
        {
            _ring.LiveEdgeLimit = _maxBufferedSamples;   // default strategy is LiveEdge
        }

        public async Task<bool> InitializeAsync()
        {
            try
            {
                // Default quantum (~10ms @ 44.1kHz), NOT LowestLatency (~2ms): each quantum
                // allocates a WinRT AudioFrame + COM buffer wrappers, whose native memory
                // pressure induces gen2 GCs. At 500 quanta/s that meant ~2 forced full
                // collections per second — measurable video frame hitches — for a latency win
                // that's noise next to the ~120ms live-edge buffer.
                var settings = new AudioGraphSettings(Windows.Media.Render.AudioRenderCategory.Media);
                var result = await AudioGraph.CreateAsync(settings);
                if (result.Status != AudioGraphCreationStatus.Success)
                {
                    InitError = result.Status.ToString();
                    return false;
                }
                _graph = result.Graph;

                var outResult = await _graph.CreateDeviceOutputNodeAsync();
                if (outResult.Status != AudioDeviceNodeCreationStatus.Success)
                {
                    InitError = outResult.Status.ToString();
                    return false;
                }

                var props = AudioEncodingProperties.CreatePcm((uint)SampleRate, (uint)Channels, 32);
                props.Subtype = MediaEncodingSubtypes.Float;
                _input = _graph.CreateFrameInputNode(props);
                _input.AddOutgoingConnection(outResult.DeviceOutputNode);
                _input.QuantumStarted += OnQuantumStarted;

                _graph.Start();
                Available = true;
                Log.Info("Audio output (WinRT AudioGraph) started");
                return true;
            }
            catch (Exception ex)
            {
                InitError = ex.Message;
                Log.Err("AudioGraph init failed; audio disabled: " + ex.Message);
                return false;
            }
        }

        /// <summary>Queue decoded PCM (interleaved int16 stereo, little-endian).</summary>
        public void EnqueuePcm16(byte[] pcm, int length)
        {
            if (!Available || pcm == null || length < 4) return;
            // Strategy behaviour (LiveEdge trims to the freshest ~120ms; Buffered never trims)
            // lives inside PcmRing, driven by LiveEdgeLimit — see PcmRingTests for the contract.
            _ring.WritePcm16(pcm, length);
        }

        private unsafe void OnQuantumStarted(AudioFrameInputNode sender, FrameInputNodeQuantumStartedEventArgs args)
        {
            try { FillQuantum(sender, args); QuantaServed++; }
            catch (Exception ex) { if (LastQuantumError == null) { LastQuantumError = ex.Message; Log.Err("audio quantum fill failed", ex); } }
        }

        private unsafe void FillQuantum(AudioFrameInputNode sender, FrameInputNodeQuantumStartedEventArgs args)
        {
            int need = args.RequiredSamples;
            if (need <= 0) return;
            int floats = need * Channels;
            var frame = new AudioFrame((uint)(floats * sizeof(float)));
            using (var buffer = frame.LockBuffer(AudioBufferAccessMode.Write))
            using (var reference = buffer.CreateReference())
            {
                // C#/WinRT: the projected reference is not a raw COM object, so a direct cast to
                // the IUnknown byte-access interface throws. Use CsWinRT's As<T>() (QueryInterface).
                var byteAccess = reference.As<IMemoryBufferByteAccess>();
                byteAccess.GetBuffer(out byte* bytes, out uint capacity);
                var dst = new Span<float>(bytes, floats);
                if (Hold) dst.Clear();      // paused: silence, keep the ring in place
                else _ring.Read(dst);       // fills; shortfall is zeroed (underrun → silence)
            }
            sender.AddFrame(frame);
        }

        public void Reset() => _ring.Reset();

        public void Dispose()
        {
            try { _graph?.Stop(); } catch { }
            try { _graph?.Dispose(); } catch { }
            _graph = null; _input = null; Available = false;
        }
    }
}
