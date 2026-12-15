# SharpAstro.SdlVulkan.Inspector.Client

A typed async client for the live-UI inspector of an app built on
[SharpAstro.SdlVulkan](https://www.nuget.org/packages/SharpAstro.SdlVulkan): connect to the running app by pid and
token, then describe its UI, click, type, drag, resize, read frame times and take screenshots, from a test or a tool.
It is what the [SharpAstro.SdlVulkan.Inspector](https://www.nuget.org/packages/SharpAstro.SdlVulkan.Inspector) MCP
server is built on, and it references neither the renderer nor DIR, so a test project takes it alone.

```bash
dotnet add package SharpAstro.SdlVulkan.Inspector.Client
```

## Usage

```csharp
using SdlVulkan.Renderer.Inspector.Client;

// pid 0 is the one running inspected app; the token defaults to DIR_INSPECTOR_TOKEN.
var client = await InspectorClient.ConnectAsync(pid: 0);
await client.ResizeAsync(900, 700);
await client.ClickAsync(120, 40);
await client.PressKeyAsync("Enter", "Ctrl");
await client.TypeTextAsync("M42");

var shot = await client.ScreenshotAsync();
File.WriteAllBytes("window.png", shot.Png);
var stats = await client.FrameStatsAsync();
Console.WriteLine($"{shot.Width} x {shot.Height}, {stats.AvgFrameMs:F1} ms a frame");
var tree = await client.DescribeUiAsync();        // the UI tree as a JsonElement
```

`ConnectAsync` finds the app in DIR's per-user registry; with pid 0 and several inspected apps running it throws an
`InspectorException` naming each app and pid. A failure the app reports throws `InspectorException` with the verb and
the app's own message. Also `DescribeLayoutAsync`, `DragAsync`, `MoveAsync`, `RestoreAsync`, `ValidationReportAsync`,
`RenderLivenessAsync` and `SignalsAsync`. `ClickAsync`, `DragAsync` and `MoveAsync` have overloads with a required
`source` string (`"mouse"`, `"touch"`, `"pen"`) to press as that pointer; unknown text is refused, and an app built before 8.2
ignores it.

The app has to have its inspector on: a Debug build always does; a Release build only when started with
`DIR_INSPECTOR=1` and `DIR_INSPECTOR_TOKEN` set, and only if it was not trimmed or AOT-published without
`-p:DirInspectorSupport=true`.

Up to 7.129 this package was `SdlVulkan.Renderer.Inspector.Client`, now deprecated in favour of this id; the
assembly and the namespace kept their names. More in the
[SdlVulkan.Renderer repository](https://github.com/SharpAstro/SdlVulkan.Renderer).
