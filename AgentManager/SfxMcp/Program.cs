using System.Text;
using AgentManager.Core.Sfx;

// The sfx MCP server (stdio): agents call sfx_list and sfx_export, and the running Agent Manager renders (SfxMcp, SfxExportServer).
Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
var pipe = SfxExportServer.DefaultPipeName;
var server = new SfxMcp((request, token) => SfxExportClient.AskAsync(pipe, request, token));
await server.RunAsync(Console.In, Console.Out, CancellationToken.None);
