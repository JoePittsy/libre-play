using System;
using System.Windows;
using System.Windows.Interop;
using Vortice.Direct3D9;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Presents D3D11-rendered BGRA frames to WPF through D3DImage + D3D9Ex shared surfaces —
    /// the zero-copy display path. The WriteableBitmap path needed a GPU→CPU readback, two
    /// managed copies and a ~7MB re-upload inside WPF's render pass for every frame; at
    /// 888x1920@60 that capped presentation at ~51/sec, and the 60→51 mismatch read as a
    /// metronomic judder. Here the video processor renders straight into textures that WPF
    /// composites — no pixels ever touch the CPU.
    ///
    /// Threading: the D3DImage and <see cref="Present"/> are UI-thread affine; the D3D9Ex device
    /// is created Multithreaded so <see cref="SetSharedTargets"/> may run on the decode thread.
    /// </summary>
    public sealed class D3D9SharedPresenter : IDisposable
    {
        private IDirect3D9Ex _d3d9;
        private IDirect3DDevice9Ex _device;
        private IDirect3DTexture9[] _textures;
        private IDirect3DSurface9[] _surfaces;
        private IDirect3DSurface9 _front;      // the ONLY surface WPF ever reads; written under Lock
        private IntPtr[] _openedHandles;
        private int _w, _h;
        private readonly object _lock = new();

        /// <summary>The WPF image source to put in the viewer. UI-thread affine.</summary>
        public D3DImage Image { get; }
        public bool Available { get; private set; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        /// <summary>Must be constructed on the UI thread (D3DImage is a DispatcherObject).</summary>
        public D3D9SharedPresenter()
        {
            try
            {
                Image = new D3DImage(96, 96);
                _d3d9 = D3D9.Direct3DCreate9Ex();
                var pp = new PresentParameters
                {
                    Windowed = true,
                    SwapEffect = SwapEffect.Discard,
                    DeviceWindowHandle = GetDesktopWindow(),
                    BackBufferWidth = 1,
                    BackBufferHeight = 1,
                    BackBufferFormat = Format.Unknown,
                    PresentationInterval = PresentInterval.Default,
                };
                _device = _d3d9.CreateDeviceEx(0, DeviceType.Hardware, GetDesktopWindow(),
                    CreateFlags.HardwareVertexProcessing | CreateFlags.Multithreaded | CreateFlags.FpuPreserve, pp);
                Available = true;
                Log.Info("D3DImage presenter ready (D3D9Ex shared-surface, zero-copy display)");
            }
            catch (Exception ex)
            {
                Log.Warn("D3DImage presenter unavailable, WriteableBitmap present will be used: " + ex.Message);
                ReleaseAll();
                Available = false;
            }
        }

        /// <summary>Open the converter's shared D3D11 render targets on the D3D9 side. Idempotent
        /// for an unchanged handle set. Any thread (device is Multithreaded).</summary>
        public bool SetSharedTargets(IntPtr[] sharedHandles, int w, int h)
        {
            if (!Available || sharedHandles == null || sharedHandles.Length == 0) return false;
            lock (_lock)
            {
                if (_openedHandles != null && _w == w && _h == h &&
                    _openedHandles.Length == sharedHandles.Length)
                {
                    bool same = true;
                    for (int i = 0; i < sharedHandles.Length; i++)
                        if (_openedHandles[i] != sharedHandles[i]) { same = false; break; }
                    if (same) return true;
                }

                try
                {
                    ReleaseTargets();
                    _textures = new IDirect3DTexture9[sharedHandles.Length];
                    _surfaces = new IDirect3DSurface9[sharedHandles.Length];
                    for (int i = 0; i < sharedHandles.Length; i++)
                    {
                        // Passing an existing handle in `ref sharedHandle` OPENS the D3D11 shared
                        // texture in D3D9 rather than allocating a new one.
                        IntPtr handle = sharedHandles[i];
                        _textures[i] = _device.CreateTexture((uint)w, (uint)h, 1,
                            Usage.RenderTarget, Format.A8R8G8B8, Pool.Default, ref handle);
                        _surfaces[i] = _textures[i].GetSurfaceLevel(0);
                    }
                    // Private front buffer: WPF composites THIS surface, and it is only ever
                    // written between D3DImage.Lock/Unlock. Pointing the D3DImage straight at a
                    // ring texture raced WPF's asynchronous composition read against the decode
                    // thread's ring rewrites — frames visibly jumped backwards.
                    _front = _device.CreateRenderTarget((uint)w, (uint)h, Format.A8R8G8B8,
                        MultisampleType.None, 0, false);
                    _openedHandles = (IntPtr[])sharedHandles.Clone();
                    _w = w; _h = h;
                    Log.Info($"D3D9 opened {sharedHandles.Length} shared targets {w}x{h} + front buffer");
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Warn("D3D9 shared-target open failed (falling back to WriteableBitmap): " + ex.Message);
                    ReleaseTargets();
                    Available = false;   // interop broken on this machine; don't retry per frame
                    return false;
                }
            }
        }

        /// <summary>UI thread: composite ring slot <paramref name="index"/>. The slot is GPU-copied
        /// into the private front buffer UNDER the D3DImage lock, so WPF's asynchronous composition
        /// read can never observe a ring slot after the decode thread has rewritten it.</summary>
        /// <summary>UI thread: try to composite ring slot <paramref name="index"/>. Returns false
        /// when the D3DImage lock could not be taken in time (WPF's render thread was mid-read) —
        /// the caller should RE-TRY the same frame next tick rather than drop it.</summary>
        public bool TryPresent(int index)
        {
            IDirect3DSurface9 source, front;
            int w, h;
            lock (_lock)
            {
                if (_surfaces == null || _front == null || index < 0 || index >= _surfaces.Length) return true; // unpresentable: consume
                source = _surfaces[index];
                front = _front;
                w = _w; h = _h;
            }

            // Screen lock / RDP / driver reset makes the D3D front buffer unavailable; consume
            // quietly — recovery is automatic because SetBackBuffer runs on every present.
            if (!Image.IsFrontBufferAvailable) return true;

            try
            {
                // TryLock, not Lock: this runs in CompositionTarget.Rendering on the UI thread,
                // and a blocking Lock can stall the whole UI if WPF's render thread holds the
                // surface. NB: per WPF's implementation, a FAILED TryLock still increments the
                // lock count, so the miss branch must Unlock.
                if (!Image.TryLock(new Duration(TimeSpan.FromMilliseconds(6))))
                {
                    Image.Unlock();
                    LockMisses++;
                    return false;    // frame stays queued; presented next tick
                }
                try
                {
                    var rect = new Vortice.Direct3D9.Rect(0, 0, w, h);
                    _device.StretchRect(source, rect, front, rect, TextureFilter.None);
                    Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, front.NativePointer);
                    Image.AddDirtyRect(new Int32Rect(0, 0, w, h));
                }
                finally { Image.Unlock(); }
                return true;
            }
            catch (Exception ex)
            {
                // An unhandled throw here is an unhandled UI-THREAD exception → process death.
                if (_presentErrors++ == 0) Log.Err("D3DImage present failed (will keep trying): " + ex.Message);
                return true;         // consume: don't retry a poisoned frame forever
            }
        }

        /// <summary>How many render ticks failed to take the D3DImage lock (contention metric).</summary>
        public long LockMisses { get; private set; }

        private long _presentErrors;

        private void ReleaseTargets()
        {
            if (_surfaces != null) foreach (var s in _surfaces) s?.Dispose();
            if (_textures != null) foreach (var t in _textures) t?.Dispose();
            _front?.Dispose(); _front = null;
            _surfaces = null; _textures = null; _openedHandles = null;
        }

        private void ReleaseAll()
        {
            ReleaseTargets();
            _device?.Dispose(); _device = null;
            _d3d9?.Dispose(); _d3d9 = null;
        }

        public void Dispose()
        {
            lock (_lock) ReleaseAll();
            Available = false;
        }
    }
}
