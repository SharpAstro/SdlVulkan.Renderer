# SharpAstro.SdlVulkan.WebView

A native browser view hosted *inside* a [SharpAstro.SdlVulkan](https://www.nuget.org/packages/SharpAstro.SdlVulkan)
window. The window system composites it over the Vulkan swapchain as a child surface; it does not go through the
Vulkan render pass. It is a package of its own so that renderer consumers who need no browser pull in no webview
dependency.

```
dotnet add package SharpAstro.SdlVulkan.WebView
```

Up to 7.129 the package was published as `SdlVulkan.Renderer.WebView`, now deprecated in favour of this id
(SharpAstro/.github#20). The assembly and the `SdlVulkan.Renderer.WebView` namespace keep their names.

## Backends

- **Windows:** `Win32WebView`, WebView2 (Edge/Chromium) through the
  [WebView2Aot](https://www.nuget.org/packages/WebView2Aot) Native AOT bindings. It needs the
  [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/), a system component that
  is not redistributed; only the loader ships, in
  [SharpAstro.SdlVulkan.WebView.Native](https://www.nuget.org/packages/SharpAstro.SdlVulkan.WebView.Native), which the
  `net10.0-windows` target pulls in for you.
- **Linux:** `GtkWebView`, WebKitGTK 4.1 embedded through X11. The SDL window must be on the X11 driver
  (`SDL_VIDEODRIVER=x11`, which works under Wayland sessions through XWayland), with the WebKitGTK 4.1 and GTK3 runtime
  installed (`apt install libwebkit2gtk-4.1-0` on Debian and Ubuntu).
- **macOS:** `WKWebView`; the backend is present but not yet implemented.

## Usage

```csharp
using SdlVulkan.Renderer;
using SdlVulkan.Renderer.WebView;
using DIR.Lib;

using var window = SdlVulkanWindow.Create("App", 1280, 800);
using var web = NativeWebView.Create();            // the platform's backend

web.NavigationCompleted += url => Console.WriteLine($"loaded {url}");
web.AttachToWindow(window);                         // parents the view into the window
web.Navigate("https://example.com");
window.GetSizeInPixels(out var w, out var h);
web.SetBounds(new RectInt(new PointInt(w, h), new PointInt(0, 0)));   // window pixel coordinates

string href = await web.ExecuteScriptAsync("location.href");   // JSON-encoded result
```

`MessageReceived` and `PostMessage(json)` carry messages between the page and the app, with the same page API
(`window.chrome.webview`) on both backends. `WebViewContentSizer` lets the page's content size drive the view's
bounds. The [repository README](https://github.com/SharpAstro/SdlVulkan.Renderer#native-webview-optional) has the
whole story: the message bridge, fit-to-content sizing, diagnostics and each backend's threading.

## Licence

MIT. See [SharpAstro/SdlVulkan.Renderer](https://github.com/SharpAstro/SdlVulkan.Renderer).
