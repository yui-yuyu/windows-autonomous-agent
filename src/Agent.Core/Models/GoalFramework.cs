using System.Text.Json.Serialization;

namespace Agent.Core.Models;

/// <summary>
/// 長期ゴールの「目的」。ゴール文（What）だけでは伝わらない、何のためか（Why）・
/// 誰が読むか・何が分かったら成功か・やらなくていいことを構造化して保持する。
/// ゴール登録時に窓口エージェントが受け答えで深掘りして聞き取り（Issue #22）、
/// 会話の中だけに置かず枠組み（GoalFramework）に記録する。プランナー・ワーカー・
/// 検証者は全員これを共有し、短期ゴールの「狙い」や方向確認の根拠にする。
/// </summary>
public sealed class GoalPurpose
{
    /// <summary>何のために使うか。</summary>
    public string Why { get; set; } = string.Empty;
    /// <summary>背景・経緯（任意）。</summary>
    public string Background { get; set; } = string.Empty;
    /// <summary>成果物の受け手（誰が読むか）。</summary>
    public string Audience { get; set; } = string.Empty;
    /// <summary>何が分かったら／できたら成功か。</summary>
    public string SuccessDefinition { get; set; } = string.Empty;
    /// <summary>やらなくていいこと（非ゴール）。</summary>
    public List<string> NonGoals { get; set; } = new();
    /// <summary>
    /// 成果物ファイルが要るか（Issue #48）。true のときだけ成果物をファイルに
    /// 残し、false／未記録（null・旧 state.json）は既定の「不要」で、結果は
    /// チャット報告（申し送り）に含める。窓口が深掘りのときに基準
    /// （依頼が成果物を求める／後で参照・再利用・共有／長くてチャットに
    /// 載せにくい／定期実行の記録）で判断して記録する。
    /// </summary>
    public bool? ArtifactFileRequired { get; set; }

    /// <summary>成果物ファイルが要るか（未記録は既定の不要）。</summary>
    [JsonIgnore]
    public bool ArtifactFileNeeded => ArtifactFileRequired == true;

    /// <summary>目的が何も記録されていないか。</summary>
    [JsonIgnore]
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Why)
        && string.IsNullOrWhiteSpace(Background)
        && string.IsNullOrWhiteSpace(Audience)
        && string.IsNullOrWhiteSpace(SuccessDefinition)
        && NonGoals.All(n => string.IsNullOrWhiteSpace(n))
        && ArtifactFileRequired is null;

    /// <summary>
    /// 目的の部分更新を取り込む（update_goal_purpose 用）。更新側で値のある項目だけを
    /// 上書きし、空の項目は既存の記録を保持する（聞き取れた分だけを足せるようにする）。
    /// 実際に値が変わった項目のラベル一覧を返す（変化が無ければ空）。
    /// </summary>
    public List<string> MergeFrom(GoalPurpose update)
    {
        var changed = new List<string>();
        void MergeText(string label, string incoming, Func<string> get, Action<string> set)
        {
            var value = (incoming ?? string.Empty).Trim();
            if (value.Length > 0 && value != get().Trim())
            {
                set(value);
                changed.Add(label);
            }
        }
        MergeText("何のため", update.Why, () => Why, v => Why = v);
        MergeText("背景", update.Background, () => Background, v => Background = v);
        MergeText("成果物の受け手", update.Audience, () => Audience, v => Audience = v);
        MergeText("成功の定義", update.SuccessDefinition,
            () => SuccessDefinition, v => SuccessDefinition = v);
        var nonGoals = update.NonGoals
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList();
        if (nonGoals.Count > 0 && !nonGoals.SequenceEqual(
                NonGoals.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim())))
        {
            NonGoals = nonGoals;
            changed.Add("やらなくていいこと");
        }
        if (update.ArtifactFileRequired is { } required
            && required != ArtifactFileRequired)
        {
            ArtifactFileRequired = required;
            changed.Add("成果物ファイルの要否");
        }
        return changed;
    }

    /// <summary>まだ記録されていない目的項目のラベル一覧（深掘りの残りを示す用）。</summary>
    public List<string> MissingFieldLabels()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Why)) missing.Add("何のため");
        if (string.IsNullOrWhiteSpace(Audience)) missing.Add("成果物の受け手");
        if (string.IsNullOrWhiteSpace(SuccessDefinition)) missing.Add("成功の定義");
        if (NonGoals.All(n => string.IsNullOrWhiteSpace(n))) missing.Add("やらなくていいこと");
        return missing;
    }

    /// <summary>
    /// プロンプトへ埋め込む目的の行一覧。未記録の項目は出さないが、
    /// 成果物ファイルの要否だけは既定（不要）も含めて常に出す（Issue #48。
    /// 出さないと各役割が「成果物はファイルに残す」前提で動いてしまう）。
    /// 目的が空かどうかは IsEmpty で判定すること。
    /// </summary>
    public List<string> ToPromptLines()
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(Why))
        {
            lines.Add($"- 目的（何のため）: {Why.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(Background))
        {
            lines.Add($"- 背景: {Background.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(Audience))
        {
            lines.Add($"- 成果物の受け手: {Audience.Trim()}");
        }
        if (!string.IsNullOrWhiteSpace(SuccessDefinition))
        {
            lines.Add($"- 成功の定義（何が分かったら／できたら成功か）: {SuccessDefinition.Trim()}");
        }
        var nonGoals = NonGoals.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList();
        if (nonGoals.Count > 0)
        {
            lines.Add($"- やらなくていいこと（非ゴール）: {string.Join("／", nonGoals)}");
        }
        lines.Add(ArtifactFileNeeded
            ? "- 成果物ファイル: 要る（専用の作業フォルダへファイルに残し、報告で所在を伝える）"
            : "- 成果物ファイル: 不要（既定。ファイルは作らず、結果は報告に含める）");
        return lines;
    }
}

/// <summary>枠組み（長期ゴール1つ分の束）の状態。</summary>
public enum GoalFrameworkStatus
{
    /// <summary>登録済みだが、まだ開始していない（切り替えで開始する）。</summary>
    Draft,
    /// <summary>エンジンが現在作業している枠組み。</summary>
    Active,
    /// <summary>長期ゴールを達成した。</summary>
    Achieved,
    /// <summary>切り替えで寝かせている（進捗は保持され、戻れば再開できる）。</summary>
    Suspended,
    /// <summary>整理済み（達成／中止した枠組みのアーカイブ。記録は残る）。</summary>
    Archived,
}

/// <summary>
/// 枠組み（フレームワーク）＝長期ゴール1つ分の束。
/// 長期ゴール本体・目的・ロードマップ・短期ゴールとバックログ・報告履歴・教訓・
/// 上司指示／介入履歴・文脈圧縮の記録・枠組み単位のトークン累計をひとまとめに持つ。
/// 複数のゴールを管理する場合は枠組みを複数立てて登録簿（AgentState.Frameworks）に
/// 並べ、エンジンがサイクルを回すのはアクティブな枠組み1つだけにする。
/// プランナー／ワーカーのセッションも枠組み単位で保持・永続化され、
/// 切り替えで別枠組みの文脈が混ざらない。
/// </summary>
public sealed class GoalFramework
{
    /// <summary>
    /// 枠組みの Id。長期ゴールの Id と同じ値を使う（旧形式からの移行で
    /// プランナー／ワーカーのセッションファイルの紐づけを引き継げるようにするため）。
    /// </summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>長期ゴール本体（版管理つき）。</summary>
    public LongTermGoal Goal { get; set; } = new();

    /// <summary>目的（何のため／背景／受け手／成功の定義／非ゴール）。</summary>
    public GoalPurpose Purpose { get; set; } = new();

    /// <summary>
    /// この枠組みを作った会話の出所（入口・相手。Issue #33）。
    /// 完了・確認待ち・エラー時の報告は、この入口へ返す。
    /// 旧 state.json や画面の「ゴール追加」では null で、画面チャット宛てとして扱う。
    /// </summary>
    public ConversationOrigin? Origin { get; set; }

    /// <summary>
    /// 派生元の枠組み Id（Issue #35）。目的は別だが素材が共通する依頼を、
    /// 親枠組みを参照する新しい枠組みとして作った場合に記録する。
    /// 派生先は親の作業フォルダを読み取り専用で見れる。通常・旧 state.json では null。
    /// </summary>
    public string? ParentFrameworkId { get; set; }

    /// <summary>
    /// 派生時点の親枠組みの要約（直近報告・成果物の所在。Issue #35）。
    /// プランナー・ワーカーの文脈へ入れ、親の中間ファイルを活用させる。
    /// </summary>
    public string? ParentContextSummary { get; set; }

    /// <summary>
    /// 枠組み専用の作業フォルダ名（frameworksRoot 配下のフォルダ名。Issue #35、
    /// 置き場所は #39）。中間ファイルと成果物はここへ置く。旧形式では
    /// frameworks/&lt;名前&gt; で保存されており、読み込み時に名前だけへ正規化する。
    /// 旧 state.json では null で、初回実行時に割り当てられる。
    /// </summary>
    public string? WorkFolderName { get; set; }

    /// <summary>派生元の作業フォルダ名（読み取り専用で見れる範囲。派生でなければ null）。</summary>
    public string? ParentWorkFolderName { get; set; }

    /// <summary>枠組みの状態。長期ゴールの状態（Goal.Status）と概ね同期する。</summary>
    public GoalFrameworkStatus Status { get; set; } = GoalFrameworkStatus.Draft;

    /// <summary>
    /// この枠組みのロードマップ。無い場合は次サイクル開始時に生成される。
    /// ゴールの版が上がったら作り直す。
    /// </summary>
    public Roadmap? Roadmap { get; set; }

    public List<ShortTermGoal> ShortTermGoals { get; set; } = new();
    public List<BacklogItem> Backlog { get; set; } = new();
    public List<CycleReport> Reports { get; set; } = new();

    /// <summary>この枠組みで完了したサイクル数（サイクル番号は枠組み単位で数える）。</summary>
    public int CycleCount { get; set; }

    /// <summary>
    /// 定時実行スケジュールの Id（Issue #32）。スケジュール枠組みでは、
    /// 長期ゴールは繰り返しの仕事そのもので、発火のたびに実行回が増える。
    /// 通常の枠組みでは null。旧 state.json でも null。
    /// </summary>
    public string? ScheduleId { get; set; }

    /// <summary>定時実行の通算実行回数（開始した回数。次回はこの値+1 回目）。</summary>
    public int ScheduleRunCount { get; set; }

    /// <summary>
    /// 現在実行中の定時実行の回（第N回）。実行中でなければ null
    /// （次回待ち・未実行）。報告へ実行回を刻むための現在値。
    /// </summary>
    public int? CurrentScheduleRunNumber { get; set; }

    /// <summary>現在実行中の定時実行の予定時刻（発火時刻）。実行中でなければ null。</summary>
    public DateTimeOffset? CurrentScheduleRunScheduledFor { get; set; }

    /// <summary>直近の定時実行が今回分を達成して次回待ちへ戻った日時。</summary>
    public DateTimeOffset? LastScheduleRunCompletedAt { get; set; }

    /// <summary>この枠組みの累計トークン消費（入力）。全体累計は AgentState 側に持つ。</summary>
    public long TotalInputTokens { get; set; }
    /// <summary>この枠組みの累計トークン消費（出力）。</summary>
    public long TotalOutputTokens { get; set; }
    /// <summary>この枠組みの累計トークン消費（合計）。</summary>
    public long TotalTokens { get; set; }
    /// <summary>この枠組みの累計のうちキャッシュから読まれたトークン（入力の内訳）。</summary>
    public long TotalCachedReadTokens { get; set; }
    /// <summary>この枠組みの累計のうちキャッシュへ書かれたトークン（入力の内訳）。</summary>
    public long TotalCacheWriteTokens { get; set; }

    /// <summary>
    /// 確認待ち中の報告のサイクル番号。null でなければ上司役の応答待ち。
    /// 枠組み単位で保持され、別の枠組みへ切り替えても確認待ちはこの枠組みに残る。
    /// </summary>
    public int? PendingAttentionCycleNumber { get; set; }

    /// <summary>やり直し指定された短期ゴールの Id。次サイクルで同じゴールを再実行する。</summary>
    public string? PendingRetryGoalId { get; set; }

    /// <summary>
    /// 停滞検知のカウンタ（Issue #37）。ロードマップの完了ステップ数が増えないまま
    /// 回ったサイクル数。ステップが進んだら 0 に戻り、閾値（既定5）に達したら
    /// エンジンが確認待ちへ回す。ロードマップ改訂でステップが変わっても、
    /// 完了数が増えていなければリセットしない（改訂で検知を逃れられないように）。
    /// 旧 state.json では 0。
    /// </summary>
    public int CyclesWithoutStepProgress { get; set; }

    /// <summary>前回の検証結果や教訓などの自由メモ（この枠組みのもの）。</summary>
    public List<string> Lessons { get; set; } = new();

    /// <summary>
    /// 枠組みメモ（Issue #44）。ワーカー／プランナーが framework_note_append で
    /// 直接追記する時系列の記録で、作業ログファイルの代わりの置き場所。
    /// 上限つき（FrameworkNotes.MaxNotes）。再開ではそのまま引き継がれ、
    /// 派生では親の直近分が引き継がれる。旧 state.json では空。
    /// </summary>
    public List<FrameworkNote> Notes { get; set; } = new();

    /// <summary>
    /// 上司役の自由文の指示（窓口チャット経由で記録）。この枠組みのプランナーが
    /// 提案時に参照する。
    /// </summary>
    public List<SupervisorInstruction> SupervisorInstructions { get; set; } = new();

    /// <summary>
    /// 上司の介入履歴（窓口のツール呼び出し）。この枠組みに対する介入だけを残し、
    /// 報告とゴールツリーで「上司の介入」として表示する。
    /// </summary>
    public List<SupervisorIntervention> Interventions { get; set; } = new();

    /// <summary>
    /// 文脈圧縮（要約圧縮）が発動した記録（この枠組みのプランナー／ワーカー分と、
    /// この枠組みがアクティブな間に起きた窓口分）。件数上限つき。
    /// </summary>
    public List<CompactionEvent> CompactionEvents { get; set; } = new();

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>確認待ち中の報告（なければ null）。</summary>
    [JsonIgnore]
    public CycleReport? PendingAttentionReport =>
        PendingAttentionCycleNumber is { } cycle
            ? Reports.FirstOrDefault(r => r.CycleNumber == cycle)
            : null;

    /// <summary>サイクル消費をこの枠組みの累計へ積む。</summary>
    public void AddUsage(TokenUsage usage)
    {
        var normalized = usage.Normalized();
        TotalInputTokens += normalized.InputTokens;
        TotalOutputTokens += normalized.OutputTokens;
        TotalTokens += normalized.TotalTokens;
        TotalCachedReadTokens += normalized.CachedReadTokens;
        TotalCacheWriteTokens += normalized.CacheWriteTokens;
        UpdatedAt = DateTimeOffset.Now;
    }

    /// <summary>
    /// 新しい枠組みを作る。枠組み Id と長期ゴール Id は同じ値にする。
    /// 状態は Draft で作り、アクティブ化はエンジン側の登録処理が決める。
    /// </summary>
    public static GoalFramework Create(string title, string description, GoalPurpose purpose)
    {
        var goal = new LongTermGoal
        {
            Title = title.Trim(),
            Description = description.Trim(),
            Status = LongTermGoalStatus.Draft,
        };
        return new GoalFramework
        {
            Id = goal.Id,
            Goal = goal,
            Purpose = purpose,
            Status = GoalFrameworkStatus.Draft,
        };
    }
}
