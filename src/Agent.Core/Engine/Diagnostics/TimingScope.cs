using Agent.Core.Engine.Runners.Shared;

namespace Agent.Core.Engine.Diagnostics;

/// <summary>
/// API 呼び出し計測（Issue #42）の文脈スコープ。ランナーの公開メソッドが
/// 役割・操作種別を宣言して開き、プロンプト組み立ての途中で差し込んだ部品
/// （状態スナップショット／目的／共有ナレッジ／スキル本文）の文字数を
/// <see cref="AddPart"/> で申告する。HTTP 層（SessionLogPolicy／SessionLog）は
/// 現在のスコープ（AsyncLocal）を読んで、呼び出しごとの計測記録へ内訳を付ける。
/// スコープが無い呼び出しでも、リクエスト本文から分かる範囲（指示文／
/// ツール定義／入力）だけで内訳を作る。計測はベストエフォートであり、
/// 失敗しても本体の処理は止めない。
/// </summary>
internal sealed class TimingScope : IDisposable
{
    private static readonly AsyncLocal<TimingScope?> CurrentScope = new();

    private readonly TimingScope? _previous;
    private readonly Dictionary<string, long> _parts = new();
    private readonly Dictionary<string, long> _instructionParts = new();
    private readonly object _gate = new();

    private TimingScope(string role, string operation)
    {
        Role = role;
        Operation = operation;
        _previous = CurrentScope.Value;
        CurrentScope.Value = this;
    }

    /// <summary>担当の役割（表示名）。</summary>
    public string Role { get; }

    /// <summary>操作・フェーズの種別（表示名）。</summary>
    public string Operation { get; }

    /// <summary>
    /// 今回ターンで送るプロンプト本文の文字数。実行ヘルパーが RunAsync の直前に
    /// 設定し、セッション履歴（入力全体から今回分を引いた残り）の推定に使う。
    /// </summary>
    public long PromptChars { get; set; }

    /// <summary>現在開いているスコープ。無ければ null。</summary>
    internal static TimingScope? Current => CurrentScope.Value;

    /// <summary>呼び出し種別に対応する計測スコープを開く。</summary>
    internal static TimingScope Begin(AgentCallKind kind)
    {
        var observation = kind.Observation();
        return Begin(observation.TimingRole, observation.TimingOperation);
    }

    /// <summary>役割・操作種別を宣言してスコープを開く。</summary>
    public static TimingScope Begin(string role, string operation) => new(role, operation);

    /// <summary>
    /// 今回ターンのプロンプト文字数を現在のスコープへ申告する。実行直前に
    /// 観測付き実行ラッパーが呼ぶ。スコープが開いていなければ何もしない。
    /// </summary>
    public static void DeclarePromptChars(string prompt)
    {
        if (CurrentScope.Value is { } scope)
        {
            scope.PromptChars = prompt.Length;
        }
    }

    /// <summary>
    /// 差し込み部品の文字数を申告する（同じラベルは合算ではなく最大値を取る。
    /// フォールバックで組み立て直した場合に二重計上しないため）。
    /// スコープが開いていなければ何もしない。
    /// </summary>
    public static void AddPart(string label, long chars)
    {
        var scope = CurrentScope.Value;
        if (scope is null || chars <= 0)
        {
            return;
        }
        lock (scope._gate)
        {
            if (!scope._parts.TryGetValue(label, out var existing) || chars > existing)
            {
                scope._parts[label] = chars;
            }
        }
    }

    /// <summary>
    /// 指示文の中に埋め込んだ部品（スキル本文等）の文字数を申告する。
    /// 内訳では指示文からこの分を分けて表示する。スコープが無ければ何もしない。
    /// </summary>
    public static void AddInstructionPart(string label, long chars)
    {
        var scope = CurrentScope.Value;
        if (scope is null || chars <= 0)
        {
            return;
        }
        lock (scope._gate)
        {
            if (!scope._instructionParts.TryGetValue(label, out var existing)
                || chars > existing)
            {
                scope._instructionParts[label] = chars;
            }
        }
    }

    /// <summary>指示文内申告済み部品のスナップショット。</summary>
    internal IReadOnlyDictionary<string, long> InstructionPartsSnapshot()
    {
        lock (_gate)
        {
            return new Dictionary<string, long>(_instructionParts);
        }
    }

    /// <summary>申告済み部品のスナップショット。</summary>
    internal IReadOnlyDictionary<string, long> PartsSnapshot()
    {
        lock (_gate)
        {
            return new Dictionary<string, long>(_parts);
        }
    }

    public void Dispose()
    {
        if (CurrentScope.Value == this)
        {
            CurrentScope.Value = _previous;
        }
    }
}
