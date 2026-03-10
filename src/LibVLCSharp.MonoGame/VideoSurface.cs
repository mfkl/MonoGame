using System;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using LibVLCSharp;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using static LibVLCSharp.MediaPlayer;
using Device = SharpDX.Direct3D11.Device;
using MapFlags = SharpDX.Direct3D11.MapFlags;
using Texture2D = Microsoft.Xna.Framework.Graphics.Texture2D;
using DxTexture2D = SharpDX.Direct3D11.Texture2D;

namespace LibVLCSharp.MonoGame
{
    public unsafe class VideoSurface : IDisposable
    {
        private readonly Device _mgDevice;
        private readonly DeviceContext _mgContext;

        private readonly Device _vlcDevice;
        private readonly DeviceContext _vlcContext;

        private DxTexture2D _sharedTexture;
        private DxTexture2D _vlcTexture;
        private RenderTargetView _vlcRTV;
        private DxTexture2D _stagingTexture;

        private byte[] _frameBuffer;
        private readonly object _frameLock = new object();
        private volatile bool _newFrameAvailable;

        private uint _videoWidth;
        private uint _videoHeight;
        private Texture2D _cachedTexture;

        private MediaPlayer _mediaPlayer;
        private bool _disposed;

        // Store delegates to prevent GC collection
        private OutputSetup _outputSetup;
        private OutputCleanup _outputCleanup;
        private SetWindow _setWindow;
        private UpdateOutput _updateOutput;
        private Swap _swap;
        private MakeCurrent _makeCurrent;
        private OutputSelectPlane _selectPlane;

        private OutputResize _reportSize;
        private IntPtr _reportOpaque;

        public VideoSurface(GraphicsDevice graphicsDevice)
        {
            var handle = graphicsDevice.Handle;
            if (handle is not Device sharpDxDevice)
                throw new InvalidOperationException(
                    "GraphicsDevice.Handle is not a SharpDX.Direct3D11.Device. " +
                    "VideoSurface requires MonoGame WindowsDX.");

            _mgDevice = sharpDxDevice;
            _mgContext = _mgDevice.ImmediateContext;

            // Enable multithread protection on MonoGame's device
            using var multithread = _mgDevice.QueryInterface<SharpDX.Direct3D11.Multithread>();
            multithread.SetMultithreadProtected(true);

            // Create a separate D3D11 device for VLC with video support
            _vlcDevice = new Device(DriverType.Hardware, DeviceCreationFlags.VideoSupport);
            _vlcContext = _vlcDevice.ImmediateContext;
        }

        public void Play(LibVLC libVLC, Media media)
        {
            Stop();

            _mediaPlayer = new MediaPlayer(libVLC);
            _mediaPlayer.Media = media;

            // Pin delegates to prevent GC
            _outputSetup = OutputSetupCallback;
            _outputCleanup = OutputCleanupCallback;
            _setWindow = SetWindowCallback;
            _updateOutput = UpdateOutputCallback;
            _swap = SwapCallback;
            _makeCurrent = MakeCurrentCallback;
            _selectPlane = SelectPlaneCallback;

            _mediaPlayer.SetOutputCallbacks(
                VideoEngine.D3D11,
                _outputSetup,
                _outputCleanup,
                _setWindow,
                _updateOutput,
                _swap,
                _makeCurrent,
                null,
                null,
                _selectPlane);

            _mediaPlayer.Play();
        }

        public void Stop()
        {
            if (_mediaPlayer != null)
            {
                _mediaPlayer.Stop();
                _mediaPlayer.Dispose();
                _mediaPlayer = null;
            }
        }

        public Texture2D GetTexture(GraphicsDevice device)
        {
            if (_videoWidth == 0 || _videoHeight == 0)
                return null;

            if (_cachedTexture != null &&
                _cachedTexture.Width == _videoWidth &&
                _cachedTexture.Height == _videoHeight)
                return _cachedTexture;

            _cachedTexture?.Dispose();
            _cachedTexture = new Texture2D(device, (int)_videoWidth, (int)_videoHeight, false, SurfaceFormat.Color);
            return _cachedTexture;
        }

        public bool UpdateTexture(Texture2D texture)
        {
            lock (_frameLock)
            {
                if (!_newFrameAvailable)
                    return false;
                _newFrameAvailable = false;
            }

            if (_vlcTexture == null || _stagingTexture == null || _frameBuffer == null)
                return false;

            // Copy MG-side shared texture view -> staging texture on MG device context
            _mgContext.CopyResource(_vlcTexture, _stagingTexture);

            // Map staging texture for CPU read
            var dataBox = _mgContext.MapSubresource(_stagingTexture, 0, SharpDX.Direct3D11.MapMode.Read, MapFlags.None);
            try
            {
                int rowPitch = dataBox.RowPitch;
                int width = (int)_videoWidth;
                int height = (int)_videoHeight;
                int bytesPerRow = width * 4;

                // Copy row by row to handle pitch != width*4
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(dataBox.DataPointer + y * rowPitch, _frameBuffer, y * bytesPerRow, bytesPerRow);
                }
            }
            finally
            {
                _mgContext.UnmapSubresource(_stagingTexture, 0);
            }

            texture.SetData(_frameBuffer);
            return true;
        }

        #region VLC Callbacks

        private bool OutputSetupCallback(ref IntPtr opaque, SetupDeviceConfig* config, ref SetupDeviceInfo setup)
        {
            setup.D3D11.DeviceContext = _vlcContext.NativePointer.ToPointer();
            Marshal.AddRef(_vlcContext.NativePointer);
            return true;
        }

        private void OutputCleanupCallback(IntPtr opaque)
        {
            ReleaseTextures();
        }

        private void SetWindowCallback(IntPtr opaque, OutputResize reportSizeChange,
            MouseMove mouseMove, MousePress mousePress, MouseRelease mouseRelease, IntPtr reportOpaque)
        {
            _reportOpaque = reportOpaque;
            _reportSize = reportSizeChange;
        }

        private bool UpdateOutputCallback(IntPtr opaque, RenderConfig* config, ref OutputConfig output)
        {
            ReleaseTextures();

            _videoWidth = config->Width;
            _videoHeight = config->Height;

            // Create shared texture on VLC's device (which we created with VideoSupport)
            _sharedTexture = new DxTexture2D(_vlcDevice, new Texture2DDescription
            {
                Width = (int)config->Width,
                Height = (int)config->Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = SharpDX.Direct3D11.ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                OptionFlags = ResourceOptionFlags.Shared
            });

            // Create render target view on VLC device for the shared texture
            _vlcRTV = new RenderTargetView(_vlcDevice, _sharedTexture);

            // Open shared texture on MonoGame's device
            using var dxgiResource = _sharedTexture.QueryInterface<SharpDX.DXGI.Resource>();
            var sharedHandle = dxgiResource.SharedHandle;
            _vlcTexture = _mgDevice.OpenSharedResource<DxTexture2D>(sharedHandle);

            // Set render target
            _vlcContext.OutputMerger.SetRenderTargets(_vlcRTV);

            // Create staging texture on MonoGame's device for CPU readback
            _stagingTexture = new DxTexture2D(_mgDevice, new Texture2DDescription
            {
                Width = (int)config->Width,
                Height = (int)config->Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = SharpDX.Direct3D11.ResourceUsage.Staging,
                CpuAccessFlags = CpuAccessFlags.Read
            });

            _frameBuffer = new byte[config->Width * config->Height * 4];

            // Set output config
            output.Union.DxgiFormat = (int)Format.R8G8B8A8_UNorm;
            output.FullRange = true;
            output.ColorSpace = ColorSpace.BT709;
            output.ColorPrimaries = ColorPrimaries.BT709;
            output.TransferFunction = TransferFunction.SRGB;
            output.Orientation = VideoOrientation.TopLeft;

            return true;
        }

        private bool MakeCurrentCallback(IntPtr opaque, bool enter)
        {
            if (enter)
            {
                // Clear the VLC render target view (VLC is about to draw)
                _vlcContext.ClearRenderTargetView(_vlcRTV, new SharpDX.Mathematics.Interop.RawColor4(0f, 0f, 0f, 1f));
            }
            else
            {
                // VLC finished rendering, signal new frame
                lock (_frameLock)
                {
                    _newFrameAvailable = true;
                }
            }
            return true;
        }

        private void SwapCallback(IntPtr opaque)
        {
            // No-op: MonoGame controls presentation
        }

        private bool SelectPlaneCallback(IntPtr opaque, UIntPtr plane, void* output)
        {
            return (ulong)plane == 0;
        }

        #endregion

        private void ReleaseTextures()
        {
            _vlcRTV?.Dispose();
            _vlcRTV = null;

            _vlcTexture?.Dispose();
            _vlcTexture = null;

            _sharedTexture?.Dispose();
            _sharedTexture = null;

            _stagingTexture?.Dispose();
            _stagingTexture = null;

            _frameBuffer = null;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            Stop();
            ReleaseTextures();

            _cachedTexture?.Dispose();
            _cachedTexture = null;

            _vlcContext?.Dispose();
            _vlcDevice?.Dispose();
        }
    }
}
