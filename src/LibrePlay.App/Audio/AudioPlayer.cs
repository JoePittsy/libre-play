using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.MediaProperties;
using WinRT;

namespace LibrePlay.App.Audio
{
    /// <summary>
    /// Plays 16-bit stereo 44.1kHz PCM (decoded from the mirroring AAC-ELD stream) through a WinRT
    /// AudioGraph — managed, no extra native dependency. Incoming PCM is buffered in a ring and
    /// pulled by the graph's frame-input node each quantum, converting int16 → float.
    /// </summary>
    public sealed class AudioPlayer : IDisposable
    {
        [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private unsafe interface IMemoryBufferByteAccess { void GetBuffer(out byte* buffer, out uint capacity); }

        private const int SampleRate = 44100;
        private const int Channels = 2;

        private AudioGraph _graph;
        private AudioFrameInputNode _input;
        private readonly object _lock = new object();
        private float[] _ring = new float[SampleRate * Channels]; // ~1s
        private int _head, _tail, _count;
        public bool Available { get; private set; }
        public string InitError { get; private set; }
        public long QuantaServed { get; private set; }
        public string LastQuantumError { get; private set; }

        public async Task<bool> InitializeAsync()
        {
            try
            {
                var settings = new AudioGraphSettings(Windows.Media.Render.AudioRenderCategory.Media)
                {
                    QuantumSizeSelectionMode = QuantumSizeSelectionMode.LowestLatency,
                };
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
            int samples = length / 2; // int16 samples (both channels)
            lock (_lock)
            {
                for (int i = 0; i + 1 < length; i += 2)
                {
                    if (_count >= _ring.Length) { break; } // ring full: drop (bound latency)
                    short s = (short)(pcm[i] | (pcm[i + 1] << 8));
                    _ring[_tail] = s / 32768f;
                    _tail = (_tail + 1) % _ring.Length;
                    _count++;
                }
            }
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
                float* dst = (float*)bytes;
                lock (_lock)
                {
                    for (int i = 0; i < floats; i++)
                    {
                        if (_count > 0) { dst[i] = _ring[_head]; _head = (_head + 1) % _ring.Length; _count--; }
                        else dst[i] = 0f; // underrun → silence
                    }
                }
            }
            sender.AddFrame(frame);
        }

        public void Reset()
        {
            lock (_lock) { _head = _tail = _count = 0; }
        }

        public void Dispose()
        {
            try { _graph?.Stop(); } catch { }
            try { _graph?.Dispose(); } catch { }
            _graph = null; _input = null; Available = false;
        }
    }
}
