using System.Runtime.InteropServices;
using AgentManager.Core.Sfx;
using Microsoft.JSInterop;

namespace AgentManager.App;

/// <summary>
/// The export service's renderer (<see cref="SfxExporter"/>): the recorder's own chain in the manager's page (<c>sfx.loadForExport</c>,
/// <c>sfx.renderForExport</c>), so an agent's export sounds exactly as the recorder plays it. The page renders off its own thread
/// (the DSP worker and an offline audio context), so the window stays smooth. <c>Main</c> attaches the page's JS runtime once it
/// has rendered; calls go through that component's dispatcher.
/// </summary>
public sealed class SfxPageRenderer : ISfxRenderer
{
    private IJSRuntime? js;

    private Func<Func<Task>, Task>? dispatch;

    public void Attach(IJSRuntime runtime, Func<Func<Task>, Task> dispatcher)
    {
        js = runtime;
        dispatch = dispatcher;
    }

    public async Task LoadAsync(float[] samples, int rate)
    {
        var base64 = Convert.ToBase64String(MemoryMarshal.AsBytes(samples.AsSpan()));
        var received = 0;
        await RunAsync(async page => received = await page.InvokeAsync<int>("sfx.loadForExport", base64, rate));
        if (received != samples.Length)
        {
            throw new InvalidOperationException($"The page received {received} of the take's {samples.Length} samples.");
        }
    }

    public async Task<float[]> RenderAsync(SoundRegion region, Dictionary<string, double> knobs, SfxVariation variation)
    {
        var bytes = Array.Empty<byte>();
        await RunAsync(async page => bytes = await page.InvokeAsync<byte[]>("sfx.renderForExport", region, knobs, variation));
        return MemoryMarshal.Cast<byte, float>(bytes).ToArray();
    }

    /// <summary>
    /// Runs the work on the page's dispatcher and waits for it to finish: the WPF dispatcher's task completes once async work has
    /// started, not when it ends (measured: the page had decoded a whole take while .NET still read 0 samples).
    /// </summary>
    private async Task RunAsync(Func<IJSRuntime, Task> work)
    {
        if (js is not { } page || dispatch is not { } run)
        {
            throw new InvalidOperationException("Agent Manager's page is still starting; try again in a moment.");
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await run(async () =>
        {
            try
            {
                await work(page);
                done.SetResult();
            }
            catch (Exception exception)
            {
                done.SetException(exception);
            }
        });
        await done.Task;
    }
}
