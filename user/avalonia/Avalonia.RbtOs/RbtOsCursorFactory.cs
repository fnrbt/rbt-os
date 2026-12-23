using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Avalonia.RbtOs;

/// <summary>
/// Lightweight cursor factory for rbt-os (the compositor renders its own hardware/software pointer).
/// </summary>
public sealed class RbtOsCursorFactory : ICursorFactory
{
    public static readonly RbtOsCursorFactory Instance = new();

    private RbtOsCursorFactory() { }

    public ICursorImpl GetCursor(StandardCursorType cursorType) => new RbtOsCursorImpl(cursorType);

    public ICursorImpl CreateCursor(Bitmap cursor, PixelPoint hotSpot) =>
        new RbtOsCursorImpl(StandardCursorType.Arrow);

    private sealed class RbtOsCursorImpl : ICursorImpl
    {
        public StandardCursorType CursorType { get; }
        public RbtOsCursorImpl(StandardCursorType cursorType) => CursorType = cursorType;
        public void Dispose() { }
    }
}
