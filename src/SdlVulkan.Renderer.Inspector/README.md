# SharpAstro.SdlVulkan.Inspector

An MCP server that lets an AI agent see and drive a running SDL3 and Vulkan app built on
[SharpAstro.SdlVulkan](https://www.nuget.org/packages/SharpAstro.SdlVulkan). It finds the apps that have their
inspector on, on this machine and the LAN, describes their UI as a tree of labelled regions, takes screenshots, reads
frame times and GPU validation, and clicks, types, drags and resizes. It is a .NET tool; the command is
`sdlvulkan-inspector`, and it speaks MCP over stdio.

```bash
dotnet tool install -g SharpAstro.SdlVulkan.Inspector
```

## Use it from an MCP client

An MCP client starts it as a child process. Without installing anything, `dnx` fetches and runs it:

```json
{
  "mcpServers": {
    "sdlvulkan-inspector": {
      "command": "dnx",
      "args": ["SharpAstro.SdlVulkan.Inspector", "--yes"],
      "env": { "DIR_INSPECTOR_TOKEN": "the same secret the app was started with" }
    }
  }
}
```

## Turn the inspector on in the app

The app calls `DebugInspector.Attach(loop, options)`. A Debug build is then always inspectable; a Release build only
when started with `DIR_INSPECTOR=1` and `DIR_INSPECTOR_TOKEN` set to a secret, which every request must carry. A
trimmed or NativeAOT app has no inspector unless it was published with `-p:DirInspectorSupport=true`.

## Tools

| Tool | What it does |
| --- | --- |
| `list_instances`, `ping` | The running apps with their inspector on (pid, app, title, address); whether one answers. |
| `describe_ui`, `describe_layout` | The clickable regions with their bounds, roles and labels, and the app's own state; the layout tree. |
| `screenshot` | A PNG of the window, optionally at a given size, put back as it was afterwards. |
| `click`, `click_label`, `press_key`, `type_text`, `scroll`, `drag`, `move`, `press_hold` | Drive it. `click_label` clicks a region by its label. `click`, `click_label`, `drag`, `move` and `press_hold` take an optional `source` (`mouse` by default, `touch`, `pen`) to press as a finger or a pen; an app built before 8.2 ignores it. |
| `resize`, `minimize`, `maximize`, `restore` | The window. |
| `frame_stats`, `render_liveness`, `validation_report`, `gpu_fault` | Frame times, whether the render thread still answers, Vulkan validation messages, a GPU fault (Debug only). |
| `list_signals`, `post_signal` | The app's named signals. |
| `batch` | Several of the above in one round trip. |

`sdlvulkan-inspector selftest` checks the bridge without MCP. Discovery uses multicast `239.255.77.91:47892`;
override with `--group` and `--port`, or `SDLVK_INSPECTOR_GROUP` and `SDLVK_INSPECTOR_PORT`. The same verbs are
available from code through
[SharpAstro.SdlVulkan.Inspector.Client](https://www.nuget.org/packages/SharpAstro.SdlVulkan.Inspector.Client).

Up to 7.129 this package was `SdlVulkan.Renderer.Inspector`, now deprecated in favour of this id. More in the
[SdlVulkan.Renderer repository](https://github.com/SharpAstro/SdlVulkan.Renderer).
