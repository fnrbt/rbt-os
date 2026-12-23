using Avalonia.Controls.Platform.Surfaces;
using Avalonia.Platform;

namespace Avalonia.RbtOs;

/// <summary>
/// <see cref="IFramebufferPlatformSurface"/> backed directly by rbt-os's shared
/// <c>Bgra8888</c> <c>Surface/1</c> buffer. On unlock, reports the dirty rectangle
/// via <c>MSG_PRESENT</c> (1).
/// </summary>
public sealed class RbtOsFramebufferSurface : IFramebufferPlatformSurface
{
    private readonly IRbtOsSurfaceTransport _transport;
    private readonly double _scaling;

    public RbtOsFramebufferSurface(IRbtOsSurfaceTransport transport, double scaling = 1.0)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _scaling = scaling;
    }

    public IFramebufferRenderTarget CreateFramebufferRenderTarget() =>
        new RbtOsFramebufferRenderTarget(_transport, _scaling);

    private sealed class RbtOsFramebufferRenderTarget : IFramebufferRenderTarget
    {
        private readonly IRbtOsSurfaceTransport _transport;
        private readonly double _scaling;

        public RbtOsFramebufferRenderTarget(IRbtOsSurfaceTransport transport, double scaling)
        {
            _transport = transport;
            _scaling = scaling;
        }

        public ILockedFramebuffer Lock()
        {
            var info = _transport.Info;
            if (info.FbVa == 0 || info.Width == 0 || info.Height == 0)
                throw new InvalidOperationException("rbt-os Surface/1 framebuffer is not mapped.");

            return new RbtOsLockedFramebuffer(
                _transport,
                new IntPtr(unchecked((long)info.FbVa)),
                new PixelSize((int)info.Width, (int)info.Height),
                (int)info.Stride,
                new Vector(96.0 * _scaling, 96.0 * _scaling));
        }

        public void Dispose() { }
    }

    private sealed class RbtOsLockedFramebuffer : ILockedFramebuffer
    {
        private readonly IRbtOsSurfaceTransport _transport;
        private bool _disposed;

        public RbtOsLockedFramebuffer(
            IRbtOsSurfaceTransport transport,
            IntPtr address,
            PixelSize size,
            int rowBytes,
            Vector dpi)
        {
            _transport = transport;
            Address = address;
            Size = size;
            RowBytes = rowBytes;
            Dpi = dpi;
        }

        public IntPtr Address { get; }
        public PixelSize Size { get; }
        public int RowBytes { get; }
        public Vector Dpi { get; }
        public PixelFormat Format => PixelFormat.Bgra8888;
        public AlphaFormat AlphaFormat => AlphaFormat.Opaque;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _transport.Present(0, 0, Size.Width, Size.Height);
        }
    }
}
