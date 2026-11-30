using System.Text.Json;
using System.IO;
using NAPS2.Images;
using NAPS2.Images.Wpf;
using NAPS2.Scan;
using AlbumScanner.Core;

if(args.FirstOrDefault(x=>x.StartsWith("--backup-state=")) is {} backup)
{
    using var sourceStore=new AlbumStore(args.FirstOrDefault(x=>x.StartsWith("--state="))?[8..]??"data");
    var target=Path.GetFullPath(backup[15..]);Directory.CreateDirectory(Path.GetDirectoryName(target)!);sourceStore.Backup(target);Console.WriteLine(target);return;
}

if(args.Contains("--app-state"))
{
    using var stateStore=new AlbumStore(args.FirstOrDefault(x=>x.StartsWith("--state="))?[8..] ?? "data");
    Console.WriteLine(JsonSerializer.Serialize(stateStore.Albums().SelectMany(a=>stateStore.Batches(a.Id)).Select(b=>new{b.Id,b.Status,b.Created,b.WorkflowVersion,SourceExists=File.Exists(b.SourcePath),DraftPreviews=stateStore.Photos(b.Id).Count(p=>!p.Deleted&&p.PreviewPath!=null&&File.Exists(p.PreviewPath)),AlbumFiles=stateStore.Photos(b.Id).Count(p=>!p.Deleted&&File.Exists(p.OutputPath))}),new JsonSerializerOptions{WriteIndented=true}));
    return;
}

if(args.FirstOrDefault(x=>x.StartsWith("--generate-benchmark-source=")) is {} generate)
{
    var target=Path.GetFullPath(generate[28..]); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    using var noise=new OpenCvSharp.Mat(1754,1275,OpenCvSharp.MatType.CV_8UC3);
    OpenCvSharp.Cv2.Randu(noise,OpenCvSharp.Scalar.All(25),OpenCvSharp.Scalar.All(230));
    using var expanded=new OpenCvSharp.Mat(); OpenCvSharp.Cv2.Resize(noise,expanded,new OpenCvSharp.Size(5100,7015));
    ImageFiles.WritePng(target,expanded); Console.WriteLine(target); return;
}

if (args.Contains("--benchmark-rotation"))
{
    var source = args.FirstOrDefault(x=>x.StartsWith("--source="))?[9..] ?? throw new ArgumentException("Provide --source with a retained scan.");
    var folder = Path.GetFullPath(args.FirstOrDefault(x=>x.StartsWith("--benchmark-folder="))?[19..] ?? "artifacts/rotation-benchmark");
    using var benchmarkStore = new AlbumStore(Path.Combine(folder,"state"));
    var benchmarkAlbum=benchmarkStore.OpenAlbum("Benchmark",Path.Combine(folder,"output"));
    var benchmarkBatch = new ScanBatch { AlbumId=benchmarkAlbum.Id,SourcePath=Path.GetFullPath(source),Dpi=600,Status="Review",WorkflowVersion=2 };
    benchmarkStore.Save(benchmarkBatch);
    var benchmarkPhoto = benchmarkStore.Reserve(benchmarkAlbum,benchmarkBatch,[new Photo { Corners=[new(0,0),new(2400,0),new(2400,3600),new(0,3600)] }]).Single();
    using var benchmarkScanner = new ScannerService();
    var benchmarkEngine = new ScanEngine(benchmarkStore,benchmarkScanner);
    benchmarkEngine.Process(benchmarkAlbum,benchmarkBatch);
    var timings = new List<double>();
    try
    {
        for (var i=0;i<12;i++)
        {
            var watch=System.Diagnostics.Stopwatch.StartNew(); benchmarkEngine.Rotate(benchmarkBatch,benchmarkPhoto.Id,1); timings.Add(watch.Elapsed.TotalMilliseconds);
        }
        Console.WriteLine(JsonSerializer.Serialize(new { RotationMilliseconds=timings, MeanMilliseconds=timings.Average(), AlbumFiles=Directory.GetFiles(benchmarkAlbum.Folder).Length },new JsonSerializerOptions{WriteIndented=true}));
    }
    finally
    {
        if((object)benchmarkEngine is IDisposable disposable) disposable.Dispose();
        if(JpegExporter.Matches(benchmarkPhoto.OutputPath,benchmarkPhoto.Hash)) File.Delete(benchmarkPhoto.OutputPath);
    }
    return;
}

if (args.Contains("--pipeline"))
{
    using var service = new ScannerService();
    var state=args.FirstOrDefault(x=>x.StartsWith("--state="))?[8..] ?? "data";
    var destination=args.FirstOrDefault(x=>x.StartsWith("--destination="))?[14..] ?? "Albums/Family";
    var name=args.FirstOrDefault(x=>x.StartsWith("--album="))?[8..] ?? "Family";
    using var store=new AlbumStore(state);
    var album=store.OpenAlbum(name,destination);
    album.Dpi=int.Parse(args.FirstOrDefault(x=>x.StartsWith("--dpi="))?[6..] ?? "600");
    using var pilotTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var devices=await service.Devices(Driver.Wia,pilotTimeout.Token);
    var device=devices.FirstOrDefault(d=>d.Name.Contains("(USB)",StringComparison.OrdinalIgnoreCase)) ?? devices.First();
    album.ScannerId=device.ID; album.Driver=(int)device.Driver; store.Save(album);
    using var engine=new ScanEngine(store,service); engine.Progress+=Console.WriteLine;
    var watch=System.Diagnostics.Stopwatch.StartNew();
    if (args.Contains("--recover"))
    {
        if(args.Contains("--redetect")) engine.RefreshDetection(album,store.Batches(album.Id).Last());
        else await engine.Recover(album);
        Console.WriteLine(JsonSerializer.Serialize(new{Batches=store.Batches(album.Id),Photos=store.Batches(album.Id).SelectMany(b=>store.Photos(b.Id))},new JsonSerializerOptions{WriteIndented=true}));
        return;
    }
    var batch=await engine.Scan(album,device,pilotTimeout.Token);
    File.WriteAllText(Path.Combine(store.DataFolder,"last-album.txt"),album.Id);
    Console.WriteLine(JsonSerializer.Serialize(new{Seconds=watch.Elapsed.TotalSeconds,Batch=batch,Photos=store.Photos(batch.Id)},new JsonSerializerOptions{WriteIndented=true}));
    return;
}

if (args.FirstOrDefault(x => x.StartsWith("--analyze=")) is { } analysis)
{
    var path=analysis[10..];
    var dpi=int.Parse(args.FirstOrDefault(x=>x.StartsWith("--dpi="))?[6..] ?? "300");
    var mode=args.Contains("--album-page") ? ScanMode.AlbumPage : ScanMode.LoosePhotos;
    using var image=ImageFiles.Read(path);
    var detected=new PhotoDetector(new ConservativeOrientationService(),args.Contains("--diagnose") ? Console.WriteLine : null).Detect(path,dpi,mode);
    Console.WriteLine(JsonSerializer.Serialize(new { image.Width, image.Height, Dpi=dpi, Count=detected.Count, Photos=detected },new JsonSerializerOptions{WriteIndented=true}));
    return;
}

using var context = new ScanningContext(new WpfImageContext());
context.SetUpWin32Worker();
var controller = new ScanController(context);
var json = new JsonSerializerOptions { WriteIndented = true };
var driver = args.Contains("--twain") ? Driver.Twain : args.Contains("--escl") ? Driver.Escl : Driver.Wia;
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
try
{
    var devices = await controller.GetDeviceList(driver);
    Console.WriteLine(JsonSerializer.Serialize(devices, json));
    foreach (var device in devices)
    {
        Console.WriteLine($"Capabilities: {device.Name}");
        try { Console.WriteLine(JsonSerializer.Serialize(await controller.GetCaps(device, timeout.Token), json)); }
        catch (Exception ex) { Console.WriteLine($"Capability query: {ex.Message}"); }
    }
    if (args.Contains("--capture"))
    {
        var selected = args.FirstOrDefault(x => x.StartsWith("--device="))?[9..];
        var device = devices.FirstOrDefault(d => selected != null && d.ID == selected)
            ?? devices.FirstOrDefault(d => d.Name.Contains("(USB)", StringComparison.OrdinalIgnoreCase))
            ?? devices.FirstOrDefault() ?? throw new InvalidOperationException("No scanner found.");
        var dpi = int.Parse(args.FirstOrDefault(x => x.StartsWith("--dpi="))?[6..] ?? "300");
        var path = args.FirstOrDefault(x => x.StartsWith("--output="))?[9..] ?? "artifacts/hardware/capture.png";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var caps = await controller.GetCaps(device, timeout.Token);
        var options = new ScanOptions { Device = device, Dpi = dpi, PaperSource = PaperSource.Flatbed,
            BitDepth = NAPS2.Images.BitDepth.Color, MaxQuality = true, PageSize = caps.FlatbedCaps?.PageSizeCaps?.ScanArea,
            AutoDeskew = false, CropToPageSize = false, ExcludeBlankPages = false };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await foreach (var image in controller.Scan(options, timeout.Token))
        {
            using (image) { image.Save(path); }
            Console.WriteLine($"Saved {Path.GetFullPath(path)} in {watch.Elapsed.TotalSeconds:F1}s at requested {dpi} dpi");
            break;
        }
    }
}
catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
