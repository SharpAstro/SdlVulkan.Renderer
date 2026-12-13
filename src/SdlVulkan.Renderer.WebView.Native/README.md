# SharpAstro.SdlVulkan.WebView.Native

The native `WebView2Loader.dll` for each Windows runtime identifier (win-x64, win-arm64, win-x86), for
[SharpAstro.SdlVulkan.WebView](https://www.nuget.org/packages/SharpAstro.SdlVulkan.WebView)'s Windows backend. It holds
no managed code.

**You do not need to reference it.** SharpAstro.SdlVulkan.WebView's `net10.0-windows` target depends on it, so a Windows
consumer gets the right loader beside its output through NuGet.

```
dotnet add package SharpAstro.SdlVulkan.WebView
```

Up to 7.129 the package was published as `SdlVulkan.Renderer.WebView.Native`, now deprecated in favour of this id
(SharpAstro/.github#20).

The loader is Microsoft's: byte for byte the one in the `Microsoft.Web.WebView2` package (the version is named in
`THIRD-PARTY-NOTICES.txt`). The Microsoft Edge WebView2 Runtime it loads is a system component and is not
redistributed here.

## Licence

The packaging is MIT (SharpAstro). `WebView2Loader.dll` is redistributed under the Microsoft.Web.WebView2 package's
licence, reproduced in `THIRD-PARTY-NOTICES.txt`, which ships in this package: an app that ships the loader ships that
notice too.
