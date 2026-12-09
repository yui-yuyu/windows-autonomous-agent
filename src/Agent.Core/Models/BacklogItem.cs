namespace Agent.Core.Models;

public enum BacklogItemStatus
{
    Pending,
    Selected,
    Dropped,
}

/// <summary>短期ゴール候補の落選分などを保持するバックログ項目。</summary>
public sealed class BacklogItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    /// <summary>優先度。小さいほど優先。</summary>
    public int Priority { get; set; } = 100;
    public BacklogItemStatus Status { get; set; } = BacklogItemStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}
