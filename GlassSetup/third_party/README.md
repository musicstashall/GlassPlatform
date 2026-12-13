# SecureUxTheme (Glass payload)

Binaries from the official [namazso/SecureUxTheme](https://github.com/namazso/SecureUxTheme)
MSIs (x86/x64), for the `SecureUxTheme\` directory in the platform MSI. To update,
extract the corresponding MSI with `/a` into `SecureUxTheme\x86\` / `x64\`.

# WebView2 SDK

Vendored from the official NuGet package:

- Package: Microsoft.Web.WebView2
- Version: 1.0.3537.50
- URL: https://www.nuget.org/api/v2/package/Microsoft.Web.WebView2/1.0.3537.50
- `WebView2.h`: `build/native/include/WebView2.h`
- `WebView2LoaderStatic.lib`: `build/native/x86/WebView2LoaderStatic.lib`
- `LICENSE.txt`: the package license, unchanged.

GlassSetup is **x86 (Win32) only**. The loader is statically linked;
`WebView2Loader.dll` is not required beside the executable.

The Microsoft Edge WebView2 **Runtime** is not vendored here. The current setup
offers an online download when it is missing; it does **not** yet meet the original
offline-Runtime goal. For current behavior, build requirements, and known gaps, see
[GlassSetup/README.md](../README.md).
