# Contributing

1. Fork, branch (`feature/...`), make your change.
2. Requirements: .NET 10 SDK (Android client also needs `dotnet workload install android` and the Android SDK; Linux audio needs `libasound2-dev`).
3. Run `dotnet test tests/EncryptItVC.Tests` and, for UI changes, `dotnet run --project tests/EncryptItVC.UiHarness <outdir>`.
4. Open a pull request describing the change and how you tested it.

Package versions live in `Directory.Packages.props`.
