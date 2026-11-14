using MatBu.Models;
using MatBu.Services;

namespace MatBu.Logic;

/// <summary>A tag with the number of jobs it is assigned to.</summary>
public sealed record JobLabelRow(JobLabel Label, int JobCount);

/// <summary>The tags of the jobs (filter and customer assignment). Everyone signed in reads them; administrators and operators change them.</summary>
public static class JobLabelLogic
{
    public const int MaxNameLength = 80;

    public static IReadOnlyList<JobLabelRow> List(Biz biz, string? search = null)
    {
        biz.RequireSignedIn();
        var data = biz.Store.ReadOverview();
        var counts = data.BackupTaskLabels.GroupBy(item => item.JobLabelId).ToDictionary(group => group.Key, group => group.Count());
        return data.JobLabels
            .Where(label => string.IsNullOrWhiteSpace(search) || label.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(label => label.Name, StringComparer.OrdinalIgnoreCase)
            .Select(label => new JobLabelRow(label, counts.GetValueOrDefault(label.Id)))
            .ToList();
    }

    public static JobLabelRow? Get(Biz biz, long id)
    {
        biz.RequireSignedIn();
        return List(biz).FirstOrDefault(row => row.Label.Id == id);
    }

    /// <summary>Creates (<paramref name="id"/> null) or changes a tag and answers its id.</summary>
    public static long Save(Biz biz, long? id, string? name, string? color)
    {
        biz.RequireEditor();
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length is < 1 or > MaxNameLength)
        {
            throw new BizException($"Der Tag-Name muss zwischen 1 und {MaxNameLength} Zeichen lang sein.", "Name");
        }

        if (trimmed.IndexOfAny(['\r', '\n']) >= 0)
        {
            throw new BizException("Der Tag-Name darf keine Zeilenumbrüche enthalten.", "Name");
        }

        var normalizedColor = JobLabelSnapshots.NormalizeColor(color ?? string.Empty);
        var data = biz.Store.ReadOverview();
        if (id is not null && data.JobLabels.All(label => label.Id != id))
        {
            throw new BizException("Den Tag gibt es nicht mehr.");
        }

        if (data.JobLabels.Any(label => label.Id != id && label.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BizException("Ein Tag mit diesem Namen existiert bereits.", "Name");
        }

        var savedId = id ?? 0;
        biz.Store.Update(current =>
        {
            var label = id is null ? null : current.JobLabels.First(item => item.Id == id);
            if (label is null)
            {
                label = new JobLabel { Id = biz.Store.NextId(current.JobLabels.Select(item => item.Id)) };
                biz.Stamp(label, created: true);
                current.JobLabels.Add(label);
            }
            else
            {
                biz.Stamp(label, created: false);
            }

            label.Name = trimmed;
            label.Color = normalizedColor;
            savedId = label.Id;
        });
        return savedId;
    }

    /// <summary>Deletes a tag that no job uses any more (a tag in use would vanish from the filters of its jobs unnoticed).</summary>
    public static void Delete(Biz biz, long id)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        if (data.JobLabels.All(label => label.Id != id))
        {
            return;
        }

        if (data.BackupTaskLabels.Any(item => item.JobLabelId == id))
        {
            throw new BizException("Der Tag ist noch Jobs zugewiesen und kann deshalb nicht gelöscht werden.");
        }

        biz.Store.Update(current => current.JobLabels.RemoveAll(label => label.Id == id));
    }
}
