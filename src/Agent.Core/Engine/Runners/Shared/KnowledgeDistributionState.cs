namespace Agent.Core.Engine.Runners.Shared;

/// <summary>セッションの直列化区間でのみ使う。保存ファイルには含めない。</summary>
internal sealed class KnowledgeDistributionState
{
    private (int? Version, string Hash)? _saved;
    private (int? Version, string Hash)? _pending;

    internal bool Prepare(int? version, string hash)
    {
        _pending = (version, hash);
        return _saved == _pending;
    }

    // 配布しないターンは前回分を維持する。圧縮時は候補も消えている。
    internal void Commit()
    {
        _saved = _pending ?? _saved;
        _pending = null;
    }

    internal void Forget() => _saved = _pending = null;
}
