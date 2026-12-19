// Adapted from DeepSeek Harness cua-windows, 5cbf6b8d614. See LICENSE.DeepSeek.txt.
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using global::Windows.Graphics.Capture;
using global::Windows.Graphics.DirectX;
using global::Windows.Graphics.DirectX.Direct3D11;
using global::Windows.Graphics.Imaging;
using global::Windows.Storage.Streams;

namespace PuddingComputer.Worker;

internal static class WindowCapture
{
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);

    internal static async Task<(byte[] Bytes, int Width, int Height)> Capture(nint hwnd, CancellationToken ct)
    {
        using var bitmap = await CaptureBitmap(hwnd, ct);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        ct.ThrowIfCancellationRequested();
        if (stream.Size is 0 or > 6 * 1024 * 1024) throw new InvalidDataException("image_too_large");
        var bytes = new byte[(int)stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        if (await reader.LoadAsync((uint)bytes.Length) != (uint)bytes.Length)
            throw new InvalidDataException("image_incomplete");
        reader.ReadBytes(bytes);
        return (bytes, bitmap.PixelWidth, bitmap.PixelHeight);
    }

    internal static async Task<(byte[] Luma, int Width, int Height)> CaptureLumaThumbnailAsync(
        nint hwnd,
        int targetWidth,
        int targetHeight,
        CancellationToken ct)
    {
        using var bitmap = await CaptureBitmap(hwnd, ct);
        ct.ThrowIfCancellationRequested();
        var srcWidth = bitmap.PixelWidth;
        var srcHeight = bitmap.PixelHeight;
        var byteLength = checked(srcWidth * srcHeight * 4);
        var buffer = new global::Windows.Storage.Streams.Buffer((uint)byteLength);
        bitmap.CopyToBuffer(buffer);
        var bgra = new byte[byteLength];
        using var reader = DataReader.FromBuffer(buffer);
        reader.ReadBytes(bgra);
        var luma = ReadOnlySamplerLoop.DownsampleBgra32ToLuma(bgra, srcWidth, srcHeight, targetWidth, targetHeight);
        return (luma, targetWidth, targetHeight);
    }

    // The caller owns the CPU bitmap. The frame wait has its own timeout; request cancellation also covers initialization and encoding.
    private static async Task<SoftwareBitmap> CaptureBitmap(nint hwnd, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!GraphicsCaptureSession.IsSupported())
            throw new InvalidOperationException("UNSUPPORTED");

        using var device = CreateCaptureDevice();
        var item = CreateItemForWindow(hwnd);
        var size = item.Size;
        if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 16000000)
            throw new InvalidOperationException("WINDOW_CHANGED");

        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
        using var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        ct.ThrowIfCancellationRequested();
        session.StartCapture();

        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalMilliseconds < 4000)
        {
            ct.ThrowIfCancellationRequested();
            // WGC requires the window to be rendering
            if (IsIconic(hwnd))
                throw new InvalidOperationException("WINDOW_MINIMIZED");
            using var frame = pool.TryGetNextFrame();
            if (frame is not null)
            {
                var contentSize = frame.ContentSize;
                if (contentSize.Width != size.Width || contentSize.Height != size.Height)
                    throw new InvalidOperationException("WINDOW_CHANGED");

                // Keep the frame alive until GPU readback settles, even when the request is cancelled.
                var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface);
                if (ct.IsCancellationRequested)
                {
                    bitmap.Dispose();
                    ct.ThrowIfCancellationRequested();
                }
                return bitmap;
            }
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("SCREENSHOT_TIMEOUT");
    }

    private static GraphicsCaptureItem CreateItemForWindow(nint hwnd)
    {
        var initHr = RoInitialize(RO_INIT_MULTITHREADED);
        if (initHr < 0 && initHr != RPC_E_CHANGED_MODE)
            Marshal.ThrowExceptionForHR(initHr);

        nint className = 0;
        nint itemPointer = 0;
        IGraphicsCaptureItemInterop? factory = null;
        try
        {
            className = global::WinRT.MarshalString.FromManaged("Windows.Graphics.Capture.GraphicsCaptureItem");
            var interopIid = typeof(IGraphicsCaptureItemInterop).GUID;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, in interopIid, out factory));
            var itemIid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            Marshal.ThrowExceptionForHR(factory.CreateForWindow(hwnd, in itemIid, out itemPointer));
            return global::WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPointer);
        }
        finally
        {
            if (itemPointer != 0) Marshal.Release(itemPointer);
            if (factory is not null) Marshal.ReleaseComObject(factory);
            if (className != 0) global::WinRT.MarshalString.DisposeAbi(className);
            // S_OK and S_FALSE require a matching call on this thread; RPC_E_CHANGED_MODE does not.
            if (initHr >= 0) RoUninitialize();
        }
    }

    private static IDirect3DDevice CreateCaptureDevice()
    {
        nint d3dDevice = 0;
        nint immediateContext = 0;
        nint dxgiDevice = 0;
        nint winrtDevice = 0;
        try
        {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(
                0, D3D_DRIVER_TYPE_HARDWARE, 0, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                0, 0, D3D11_SDK_VERSION, out d3dDevice, out _, out immediateContext));
            var dxgiDeviceIid = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3dDevice, in dxgiDeviceIid, out dxgiDevice));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out winrtDevice));
            return global::WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevice);
        }
        finally
        {
            // The projection owns its references; release only the raw references returned by the native APIs.
            if (winrtDevice != 0) Marshal.Release(winrtDevice);
            if (dxgiDevice != 0) Marshal.Release(dxgiDevice);
            if (immediateContext != 0) Marshal.Release(immediateContext);
            if (d3dDevice != 0) Marshal.Release(d3dDevice);
        }
    }

    private const uint RO_INIT_MULTITHREADED = 1;
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(nint window, in Guid iid, out nint result);

        [PreserveSig]
        int CreateForMonitor(nint monitor, in Guid iid, out nint result);
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(uint initType);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint activatableClassId, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IGraphicsCaptureItemInterop factory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint pAdapter, uint driverType, nint software, uint flags,
        nint pFeatureLevels, uint featureLevels, uint sdkVersion,
        out nint ppDevice, out uint pFeatureLevel, out nint ppImmediateContext);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
