using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SdlVulkan.Renderer.Inspector;
using SdlVulkan.Renderer.Inspector.Client;

// Stdio MCP server bridging an AI agent to running Debug-build SDL3+Vulkan apps. Spawned by the
// MCP client (e.g. Claude Code) as a child process via `dnx SdlVulkan.Renderer.Inspector --yes`.
// All logging goes to stderr -- stdout is the JSON-RPC channel and must stay clean.
//
// Discovery overrides (optional): --group <multicast-ip> / --port <n>, or the
// SDLVK_INSPECTOR_GROUP / SDLVK_INSPECTOR_PORT environment variables. Defaults match the framework.

var group = IPAddress.Parse(GetOption("--group", "SDLVK_INSPECTOR_GROUP") ?? "239.255.77.91");
var port = int.TryParse(GetOption("--port", "SDLVK_INSPECTOR_PORT"), out var p) ? p : 47892;

// Headless protocol self-test (no MCP server): discover + ping + describe + screenshot, then exit.
if (Array.Exists(args, a => a == "selftest"))
{
    return await SelfTest.RunAsync(new InspectorDiscoveryClient(group, port), new InspectorSocketClient());
}

// An MCP server starts in whatever directory its client was started in, often a whole source tree. The default host
// makes that directory its content root and watches it recursively to reload appsettings.json, so every file a build,
// git or an editor renames under it woke this idle server: one spent ~40% of a core for two days under source\repos.
// Nothing here reads appsettings.json or user secrets (options come from arguments and environment variables), so
// root the host at its own install directory and do not watch for config changes at all.
var hostConfiguration = new ConfigurationManager();
// A source of its own: a value set through the indexer lands in the manager's default source, which the builder's
// next configuration change rebuilds empty, so reload stayed on and the appsettings*.json watchers came back.
hostConfiguration.AddInMemoryCollection(new Dictionary<string, string?> { ["hostBuilder:reloadConfigOnChange"] = "false" });
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    Configuration = hostConfiguration,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});

builder.Services.AddSingleton(new InspectorDiscoveryClient(group, port));
builder.Services.AddSingleton<InspectorSocketClient>();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInstructions = """
            SdlVulkan live UI inspector -- discover and drive running SDL3+Vulkan apps
            built on SdlVulkan.Renderer (e.g. TianWen GUI). The target app must call DebugInspector.Attach
            and run with DIR_INSPECTOR=1 and DIR_INSPECTOR_TOKEN set; a trimmed or NativeAOT publish has
            no inspector unless it was published with -p:DirInspectorSupport=true.
            Tools:
              - list_instances   Discover running instances (local + LAN). Start here.
              - ping             Confirm an instance is alive.
              - describe_ui      The live clickable-region tree (bounds + role + label) + app state.
              - screenshot       PNG of the instance's current window frame.
              - click / click_label   Synthesize a mouse click by pixel or by button label.
              - click, click_label, drag, move, press_hold   Take an optional source (mouse, touch or pen;
                                 default mouse) to press as a finger or a pen; a pen also fires the
                                 app's OnPenSeen. Unknown text is refused. An app built on
                                 SharpAstro.SdlVulkan before 8.2 ignores it and gets mouse input.
              - press_key / type_text  Inject keyboard input.
              - move             Pointer motion with NO button held -- hover. The only verb that
                                 reaches a hover highlight, tooltip or cursor change; click, drag and
                                 press_hold all arrive with a button down.
              - list_signals / post_signal   Inspect + post named app signals.
            When multiple instances are running, pass instance=<pid> (see list_instances).
            """;
    })
    .WithStdioServerTransport()
    .WithRequestFilters(filters => filters.AddCallToolFilter(InspectorErrorFilter.Create()))
    .WithTools<InspectorTools>();

await builder.Build().RunAsync();
return 0;

string? GetOption(string argName, string envName)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (args[i] == argName)
            return args[i + 1];
    return Environment.GetEnvironmentVariable(envName);
}
