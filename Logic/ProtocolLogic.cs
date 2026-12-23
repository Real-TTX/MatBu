using MatBu.Models;

namespace MatBu.Logic;

/// <summary>A step of a run's protocol with its run (null when the run was removed) and the name of its job.</summary>
public sealed record ProtocolEntry(JobStep Step, TransferJob? Run, string JobName);

/// <summary>The filter of the protocol: free text, a stage and a state (empty or "Alle" for all), the sort ("newest" or "oldest").</summary>
public sealed record ProtocolFilter(string? Search = null, string? Stage = null, string? State = null, string? Sort = null);

/// <summary>The steps that match a filter and the stages and states the filter offers.</summary>
public sealed record ProtocolList(IReadOnlyList<ProtocolEntry> Entries, IReadOnlyList<string> Stages, IReadOnlyList<string> States);

/// <summary>The protocol of all runs: their technical steps, messages, instances and paths. The hints of somebody's computer stay with that person (<see cref="Ownership"/>).</summary>
public static class ProtocolLogic
{
    public static ProtocolList List(Biz biz, ProtocolFilter filter)
    {
        biz.RequireEditor();
        var data = biz.Store.Read();
        var runs = data.TransferJobs.ToDictionary(item => item.Id);
        var entries = data.JobSteps.Where(step => biz.MayRead(step, runs.GetValueOrDefault(step.TransferJobId)?.OwnerUserId ?? 0)).Select(step =>
        {
            var run = runs.GetValueOrDefault(step.TransferJobId);
            var name = !string.IsNullOrWhiteSpace(run?.TaskName) ? run.TaskName : $"Job #{run?.TaskId ?? 0}";
            return new ProtocolEntry(step, run, name);
        });

        var search = filter.Search?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            entries = entries.Where(entry =>
                entry.JobName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entry.Step.Stage.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entry.Step.State.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entry.Step.Message.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entry.Step.InstanceName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entry.Step.Location.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        if (TransferJobLogic.IsFilterValue(filter.Stage))
        {
            entries = entries.Where(entry => entry.Step.Stage.Equals(filter.Stage!.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (TransferJobLogic.IsFilterValue(filter.State))
        {
            entries = entries.Where(entry => entry.Step.State.Equals(filter.State!.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        // The id breaks ties: steps written in the same moment keep the order they were written in.
        entries = filter.Sort == "oldest"
            ? entries.OrderBy(entry => entry.Step.CreateDate).ThenBy(entry => entry.Step.Id)
            : entries.OrderByDescending(entry => entry.Step.CreateDate).ThenByDescending(entry => entry.Step.Id);

        return new ProtocolList(entries.ToList(), DistinctValues(data.JobSteps.Select(step => step.Stage)), DistinctValues(data.JobSteps.Select(step => step.State)));
    }

    private static IReadOnlyList<string> DistinctValues(IEnumerable<string> values) => values
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
        .ToList();
}
