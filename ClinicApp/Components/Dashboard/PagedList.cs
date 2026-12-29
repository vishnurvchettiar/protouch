namespace ClinicApp.Components.Dashboard;

/// <summary>One page of a list. The page number is kept in range, so filtering a list never leaves an empty page.</summary>
public sealed record PagedList<T>(List<T> Items, int Page, int PageCount)
{
    public static PagedList<T> From(IEnumerable<T> source, int page, int size)
    {
        var all = source.ToList();
        var count = Math.Max(1, (all.Count + size - 1) / size);
        page = Math.Clamp(page, 1, count);
        return new(all.Skip((page - 1) * size).Take(size).ToList(), page, count);
    }
}
