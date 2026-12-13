# Third-party components

Album Scanner dynamically links unmodified open-source packages. The portable ZIP includes the app's `LICENSE`, dependency versions in `dependency-versions.json`, and package-supplied license and notice files in `licenses/`. That folder includes the .NET runtime license and third-party notices and the Windows Desktop runtime license. Each filename identifies its package and version.

- NAPS2 SDK, image adapters, WIA support and helper components: [NAPS2 source](https://github.com/cyanfish/naps2), principally LGPL 2.1 or later. The SDK NuGet metadata identifies source commit `f914a4ec2af090aca4fa55eb3242ec91641482c3` for version 1.6.0. Libraries remain separate DLLs and can be replaced by compatible versions; no single-file linking or trimming is used.
- OpenCvSharp and native OpenCV runtime: [OpenCvSharp source](https://github.com/shimat/opencvsharp), Apache 2.0; upstream native components include their own notices.
- Microsoft.Data.Sqlite and .NET: [EF Core source](https://github.com/dotnet/efcore) and [runtime source](https://github.com/dotnet/runtime), MIT.
- SQLitePCLRaw: [source](https://github.com/ericsink/SQLitePCL.raw), Apache 2.0; SQLite native engine has its own public-domain dedication.
- xUnit and Microsoft.NET.Test.Sdk are development-only test dependencies and are not included in the desktop publish.

Consult each package's supplied license for its exact terms and notices. No third-party photo-orientation weights are bundled.
