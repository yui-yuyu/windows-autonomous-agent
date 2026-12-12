using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>窓口チャットの1ターンの結果（画面側の後処理用）。</summary>
/// <param name="ReplyText">窓口の返答文（画面に表示済みのものと同じ）。</param>
/// <param name="AppliedResponse">このターンで確認応答が適用された場合、その種別（状態の変化から検出）。無ければ null。</param>
/// <param name="RespondedReport">応答が適用された確認待ち報告。画面の再表示用。無ければ null。</param>
/// <param name="InstructionRecorded">このターンで上司指示が状態ストアへ記録されたか（状態の変化から検出）。</param>
/// <param name="FrameworkChanged">このターンで枠組みの登録簿が変わったか（追加・切り替え・アーカイブ。状態の変化から検出）。</param>
/// <param name="Usage">このターンで消費したトークン（窓口分）。</param>
public sealed record FrontDeskTurnResult(
    string ReplyText,
    SupervisorResponseKind? AppliedResponse,
    CycleReport? RespondedReport,
    bool InstructionRecorded,
    bool FrameworkChanged,
    TokenUsage Usage);

/// <summary>
/// 窓口チャット（Phase C / Issue #13）の仲介役。
/// 会話履歴は状態ストア（AgentState.ChatHistory）へ記録する。
/// 状態への作用（ゴール登録・切り替え・アーカイブ・確認応答・上司指示・中止・
/// 一時停止/再開）は、窓口セッションの関数ツールが IFrontDeskActions ブリッジ
/// 経由でエンジン／状態ストアを通して行うため、このサービス自体は作用の解釈も
/// 適用もしない。ターン前後の状態の変化（確認待ちの解除、上司指示の増加、
/// 登録簿の変化）を検出して画面側の後処理へ伝えるだけである。
/// 会話履歴は枠組み横断で1つに保ち、切り替えで消えない。
/// エンジンがサイクル実行中でもチャットは使える（スナップショットはその時点の状態）。
/// </summary>
public sealed class FrontDeskService
{
    /// <summary>会話履歴の保持上限（件数）。古いものから落とす。</summary>
    public const int MaxChatHistoryMessages = 200;

    private readonly IAgentRunner _runner;
    private readonly GoalCycleEngine _engine;
    private readonly SemaphoreSlim _turnLock = new(1, 1);

    public FrontDeskService(IAgentRunner runner, GoalCycleEngine engine)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    /// <summary>
    /// 上司役の発話を1ターン処理する。発話と返答は状態の会話履歴へ残す。
    /// 作用系は窓口のツール呼び出し（ブリッジ経由）でターン中に適用される。
    /// </summary>
    public async Task<FrontDeskTurnResult> SendAsync(
        string userText, CancellationToken cancellationToken = default)
    {
        var text = userText.Trim();
        if (text.Length == 0)
        {
            throw new ArgumentException("発話が空です。", nameof(userText));
        }
        await _turnLock.WaitAsync(cancellationToken);
        try
        {
            var state = _engine.State;
            var activeBefore = state.ActiveFramework;
            var pendingBefore = activeBefore?.PendingAttentionCycleNumber;
            var instructionsBefore = activeBefore?.SupervisorInstructions.Count ?? 0;
            var frameworksBefore = state.Frameworks.Count;
            var activeIdBefore = state.ActiveFrameworkId;
            AppendChatMessage(state, ChatRole.Supervisor, text);

            var reply = await _runner.ChatWithFrontDeskAsync(
                state, text, _engine.Phase, _engine.RunState, _engine.LoopError,
                cancellationToken);
            var totalUsage = reply.Usage;
            var replyText = reply.Text;

            // 状態の変化から、このターンで起きた作用を検出する（画面の再表示用）
            CycleReport? respondedReport = null;
            SupervisorResponseKind? applied = null;
            if (pendingBefore is { } cycleNumber
                && activeBefore is not null
                && activeBefore.PendingAttentionCycleNumber is null)
            {
                respondedReport = activeBefore.Reports
                    .FirstOrDefault(r => r.CycleNumber == cycleNumber);
                applied = respondedReport?.SupervisorResponses.LastOrDefault()?.Kind;
            }
            var instructionRecorded =
                (state.ActiveFramework?.SupervisorInstructions.Count ?? 0) > instructionsBefore;
            var frameworkChanged = state.Frameworks.Count != frameworksBefore
                                   || state.ActiveFrameworkId != activeIdBefore;

            // チャットの消費トークンも全体の累計へ反映する（サイクル外の消費も漏らさない。
            // 窓口は枠組み横断のため、枠組み単位の累計には積まない）
            if (totalUsage.InputTokens > 0 || totalUsage.OutputTokens > 0 || totalUsage.TotalTokens > 0)
            {
                state.AddUsage(totalUsage);
            }

            AppendChatMessage(state, ChatRole.Front, replyText);
            return new FrontDeskTurnResult(
                replyText, applied, respondedReport, instructionRecorded, frameworkChanged,
                totalUsage.Normalized());
        }
        finally
        {
            _turnLock.Release();
        }
    }

    /// <summary>会話履歴へ1件追加し、上限を超えた分は古いものから落とす。</summary>
    private static void AppendChatMessage(AgentState state, ChatRole role, string text)
    {
        state.ChatHistory.Add(new ChatMessageRecord
        {
            Role = role,
            Text = text,
            SentAt = DateTimeOffset.Now,
        });
        while (state.ChatHistory.Count > MaxChatHistoryMessages)
        {
            state.ChatHistory.RemoveAt(0);
        }
    }
}
