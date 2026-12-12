namespace GH3_Sync;

public sealed class NotificationHistory
{
    public sealed record Entry(string Title, string Detail, DateTime Time, int Count, bool Unread);
    private readonly List<Entry> _items = [];
    public int Unread => _items.Count(entry => entry.Unread);

    public void Add(string title, string detail, DateTime now)
    {
        var last = _items.FirstOrDefault();
        int count = 1;
        if (last != null && last.Title == title && last.Detail == detail && now >= last.Time && now - last.Time <= TimeSpan.FromSeconds(30))
        {
            count += last.Count;
            _items.RemoveAt(0);
        }
        _items.Insert(0, new(title, detail, now, count, true));
        if (_items.Count > 50) _items.RemoveAt(_items.Count - 1);
    }

    public IEnumerable<Entry> Filter(string search, bool unreadOnly) => _items.Where(item =>
        (!unreadOnly || item.Unread) && (item.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
            || item.Detail.Contains(search, StringComparison.OrdinalIgnoreCase)));

    public void MarkRead()
    {
        for (int i = 0; i < _items.Count; i++) _items[i] = _items[i] with { Unread = false };
    }

    public void Dismiss(Entry entry) => _items.Remove(entry);
    public void Clear() => _items.Clear();
}
