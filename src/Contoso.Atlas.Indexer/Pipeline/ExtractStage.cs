using System.Threading.Channels;
using Contoso.Atlas.Core.Chunking;
using Contoso.Atlas.Core.Configuration;
using Contoso.Atlas.Core.Extraction;
using Contoso.Atlas.Core.Llm;
using Microsoft.Extensions.Options;

namespace Contoso.Atlas.Indexer.Pipeline;

/// <summary>
/// Chapter 7's extractor over every text unit, two at a time (Listing 13.2): a producer skips units whose extraction
/// output exists and feeds the rest through a bounded channel; consumers call the extractor under the unit's cache
/// scope and store each result (a quarantine entry included) as the unit's output.
/// </summary>
public sealed class ExtractStage(EntityExtractor extractor, IStageOutputStore outputs, IOptions<IndexingOptions> indexing,
    ExtractionPrompts prompts, GpuSchedule? schedule = null) : IIndexStage
{
    public string Name => "extract";

    public string Version => prompts.Version;

    public async Task RunAsync(IndexRunContext run, CancellationToken ct)
    {
        var units = Channel.CreateBounded<TextUnit>(new BoundedChannelOptions(64)
            { FullMode = BoundedChannelFullMode.Wait, SingleWriter = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task producer = ProduceAsync(run, units.Writer, stop.Token);
        Task consumers = Parallel.ForEachAsync(units.Reader.ReadAllAsync(stop.Token),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = indexing.Value.MaxDegreeOfParallelism, // = OLLAMA_NUM_PARALLEL
                CancellationToken = stop.Token
            },
            async (unit, token) =>
            {
                using var scope = CacheScope.Begin(unit.Id);           // Section 13.3
                if (schedule is not null) await schedule.WaitForGpuAsync(token);   // Chapter 19: questions win
                UnitExtraction result = await extractor.ExtractAsync(unit, token);
                await outputs.PutAsync(Name, StageKeys.Extraction(unit, run.Versions), result, token);
                run.Progress.Completed(Name, result);
            });

        try { await consumers; }
        catch { await stop.CancelAsync(); throw; }  // a producer waiting on a full channel must not hang
        finally { await producer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
    }

    private async Task ProduceAsync(IndexRunContext run, ChannelWriter<TextUnit> writer, CancellationToken ct)
    {
        try
        {
            await foreach (TextUnit unit in run.TextUnitsAsync(ct))
            {
                if (await outputs.HasAsync(Name, StageKeys.Extraction(unit, run.Versions), ct))
                    run.Progress.Skipped(Name);                 // finished in an earlier attempt
                else
                    await writer.WriteAsync(unit, ct);           // waits while the channel is full
            }
            writer.TryComplete();
        }
        catch (Exception ex) { writer.TryComplete(ex); throw; }
    }
}
