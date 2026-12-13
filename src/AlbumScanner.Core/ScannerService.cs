using System.IO;
using NAPS2.Images;
using NAPS2.Images.Wpf;
using NAPS2.Scan;

namespace AlbumScanner.Core;

public interface IScannerService : IDisposable
{
    Task<List<ScanDevice>> Devices(Driver driver, CancellationToken token);
    Task<ScanCaps> Capabilities(ScanDevice device, CancellationToken token);
    Task Capture(ScanDevice device, int dpi, string path, CancellationToken token);
}
public sealed class ScannerService : IScannerService
{
    private readonly ScanningContext context = new(new WpfImageContext());
    private readonly ScanController controller;
    private readonly SemaphoreSlim acquisition = new(1);
    public ScannerService() { context.SetUpWin32Worker(); controller = new(context); }
    public async Task<List<ScanDevice>> Devices(Driver driver, CancellationToken token)
    {
        var result = new List<ScanDevice>();
        await foreach (var device in controller.GetDevices(driver, token)) result.Add(device);
        return result;
    }
    public async Task<ScanCaps> Capabilities(ScanDevice device, CancellationToken token)
    {
        await acquisition.WaitAsync(token);
        try { return await controller.GetCaps(device, token); }
        finally { acquisition.Release(); }
    }
    public async Task Capture(ScanDevice device, int dpi, string path, CancellationToken token)
    {
        await acquisition.WaitAsync(token);
        try
        {
            var caps = await controller.GetCaps(device, token);
            if (caps.FlatbedCaps == null) throw new InvalidOperationException("This device did not report a flatbed. Select a scanner with a flatbed.");
            if (caps.FlatbedCaps.DpiCaps?.Values is { } values && !values.Contains(dpi))
                throw new InvalidOperationException($"The selected driver does not support {dpi} dpi.");
            var area = caps.FlatbedCaps.PageSizeCaps?.ScanArea ?? throw new InvalidOperationException("The driver did not report the full scan area. Try another connection.");
            var options = new ScanOptions { Device = device, PaperSource = PaperSource.Flatbed, PageSize = area,
                BitDepth = BitDepth.Color, Dpi = dpi, MaxQuality = true, AutoDeskew = false,
                CropToPageSize = false, StretchToPageSize = false, ExcludeBlankPages = false, UseNativeUI = false };
            var partial = path + ".capture.png";
            await foreach (var image in controller.Scan(options, token))
            {
                using (image) image.Save(partial);
                File.Move(partial, path, false);
                return;
            }
            throw new IOException("The scanner returned no image. The batch remains in the journal.");
        }
        finally { acquisition.Release(); }
    }
    public void Dispose() { context.Dispose(); acquisition.Dispose(); }
}
