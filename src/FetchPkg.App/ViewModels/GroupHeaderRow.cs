namespace FetchPkg.App.ViewModels;

/// <summary>A non-selectable heading row in the downloads list ("Active", "Queued", …).</summary>
public sealed class GroupHeaderRow
{
    public GroupHeaderRow(string title, int count)
    {
        Title = title;
        Count = count;
    }

    public string Title { get; }
    public int Count { get; }
    public string CountText => $"({Count})";
    public bool IsSelectable => false;
}
