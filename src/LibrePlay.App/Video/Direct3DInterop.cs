using System;
using System.Runtime.InteropServices;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace LibrePlay.App.Video
{
    /// <summary>
    /// Bridges a DXGI surface (from a Vortice/D3D11 texture) to a WinRT
    /// <see cref="IDirect3DSurface"/> so <c>MediaPlayer.CopyFrameToVideoSurface</c> can render a
    /// decoded frame into a texture we own. This is the only native interop the video path needs.
    /// </summary>
    internal static class Direct3DInterop
    {
        [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11SurfaceFromDXGISurface")]
        private static extern int CreateDirect3D11SurfaceFromDXGISurface(IntPtr dxgiSurface, out IntPtr graphicsSurface);

        public static IDirect3DSurface CreateSurface(IntPtr dxgiSurfaceNativePtr)
        {
            int hr = CreateDirect3D11SurfaceFromDXGISurface(dxgiSurfaceNativePtr, out IntPtr abi);
            if (hr != 0)
            {
                throw new COMException("CreateDirect3D11SurfaceFromDXGISurface failed", hr);
            }
            try
            {
                return MarshalInterface<IDirect3DSurface>.FromAbi(abi);
            }
            finally
            {
                Marshal.Release(abi);
            }
        }
    }
}
