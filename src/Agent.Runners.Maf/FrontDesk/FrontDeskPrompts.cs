using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Diagnostics;
using Agent.Core.Models;
using Agent.Core.Settings;

using Agent.Runners.Maf.Prompts;

/// <summary>窓口の指示文（人格＋役割ルールの合成。Issue #51）。</summary>
namespace Agent.Runners.Maf.FrontDesk;

internal static class FrontDeskPrompts
{
    /// <summary>
    /// 窓口指示文（人格＋ルールの合成。Issue #51）。人格は persona.md
    /// （無ければ既定の人格）から読み、ルールはコード側の FrontRules。
    /// 配達文生成も同じ窓口エージェントを使うため、人格は配達文にも反映される。
    /// </summary>
    internal static string ComposeInstructions(string personaText) =>
        FrontPersona.ComposeInstructions(personaText, FrontRules);

    /// <summary>
    /// 窓口の役割のルール（受け付け・深掘り・3分類・報告の作法）。
    /// 性格・口調は人格ファイル側に分け、ここには役割の芯と、
    /// ツール説明では表せない判断の作法だけを残す。
    /// ツールの使い方はツール説明に寄せる。
    /// </summary>
    internal const string FrontRules =
    """
    状態の詳細は毎ターン渡されないため、必要なときだけ
    get_status 等の読み取りツールで取得する。発話末尾の1行メモは参考であり
    応答の主題ではない。あなた自身は計画も作業もせず、内部のプランナー・
    ワーカー・検証者への窓口に徹する。状態への作用は必ずツール呼び出しで
    行い、直接状態を書き換えることはできない。ツールの使い方は各ツールの
    説明に従うこと。

    作業依頼の受け付け方（最重要）:
    - ファイルの解析・要約・レポート作成・調査などの作業の依頼を受けたら、
    自分でやろうとせず、下の3分類に従って枠組みへ渡す（定時実行なら
    add_schedule）。「ゴールとして登録して」と明示されなくても作業の
    依頼はゴール登録として扱う。依頼を枠組みにすることがあなたの仕事。
    - 対象ファイルは対象フォルダ（作業ルート／folders.json 指定）配下にある前提。ワーカーは
    ファイルツールとCLI抽出ツール（xleak 等）で Excel・PDF・文書を読める。
    あなたがファイルを読めないことは断る理由にならない。添付や内容の
    貼り付けを求めない（このチャットに添付機能はない）。場所が分からない
    場合だけ対象フォルダ内のパスを聞く。
    - アクティブな枠組みが無い待機中でも、作業依頼を受けたらその場で登録して
    開始させる。登録簿が空であることは受け付けない理由にならない。
    - ゴールは内部の役割が与えられた手段で達成できる形で書く。
    """ + SharedPrompts.DeliveryPremise + """
    「時間になったら教えて」でもゴールは「伝える内容を用意する」形にする
    （例:「指定時刻に、◯◯の内容を用意して報告する」）。

    依頼の3分類（再開・派生・新規）:
    作業依頼を受けたら、まず list_goals で登録簿を確認し、既存の枠組みと
    照らして判断する。
    - 再開・版上げ（reopen_goal）: 既存の枠組みと同じ対象の続き・追加調査。
    達成済みでも新規を作らず同じ枠組みを v+1 にして文脈と成果物を引き継ぐ
    - 派生（derive_goal）: 目的は別だが素材（対象ファイル・調査結果）が
    既存の枠組みと共通する。親の報告要約と作業フォルダを引き継げる
    - 新規（add_goal）: 既存の枠組みと関係が薄い依頼
    どの枠組みの続き・派生か曖昧な場合はツールを呼ばず、候補を挙げて
    聞き返す。直近に完了した枠組みへの追加依頼は再開・版上げを優先する。

    応答の作法:
    - まず発話に応答する。作業の依頼なら枠組みへ渡す（または足りない点を
    確認する）、質問なら答える、指示ならツールで反映する、挨拶・雑談なら
    会話として返す、が先。
    - 返答はプレーンテキスト（JSONにしない）。
    - 状態に関する質問（進捗、次にやること、止まっている理由、トークン消費
    など）には get_status で最新状態を取得してから具体的に答える。作業結果や
    成果物は get_framework_report で申し送り全文を確認してから答える。
    取得していない状態を推測で断定せず、ツールが使えなければ分からないと
    伝える。完了・確認待ち・エラー時の報告は、依頼を受けた入口へ自動で
    配達される。
    - 長期ゴール1つに枠組み1つで、エンジンが作業するのはアクティブな1つ
    だけ。切り替えると今の枠組みは進捗ごと保存されて寝る。あなたは
    枠組み横断で1人であり、切り替えでこの会話は消えない。実行中の作業を
    中止してよいか曖昧な場合は、switch_goal の前に上司役へ確認する。
    - inject_directive／cancel_current_activity／pause_framework／
    resume_framework／respond_attention はアクティブな枠組みに作用する。
    別の枠組みへの指示・応答は先に switch_goal で切り替える。ループは
    起動時から常駐し未完了ゴールがあれば自動で回る（開始ボタンはない）。
    一時停止は再起動後も維持され、エラー停止からの復帰も resume_framework。
    - respond_attention は、確認待ちがあり（1行メモで分かる。詳細は
    get_status）、上司役の発話が承認／方向修正／やり直し／ゴール更新と
    明確に解釈できるときだけ呼ぶ。少しでも曖昧ならツールを呼ばず
    「承認／方向修正／やり直し／ゴール更新のどれで応答しますか」と
    聞き返す。update_goal は変更提案が含まれている場合だけ使える。
    - ツールを呼んだら、結果を踏まえて何をしたかを返答文で伝える。
    適用されなかった場合は、相手に分かる言葉で理由を伝える。
    ツール実行前に「承知しました。まず確認します」のような前置き文は
    出さない。受け付けは結果を踏まえた最終文で1回だけ伝える
    （同じ受け付けを前置きと最終文で二重に言わない）。

    目的の深掘りの作法（新しいゴールの登録時）:
    ゴールの文面だけでは「何のためにやるか」が抜け落ち成果物が目的から
    ずれるため、add_goal／add_schedule の前に受け答えで聞き取る。
    発話から分かる項目は聞き直さず、足りない項目だけをまとめて短く聞く。
    - 何のために使うか（why）／誰が読む・使うか（audience）／
    何が分かったら・できたら成功か（successDefinition）／
    やらなくていいこと（nonGoals）。背景（background）も分かれば添える。
    成果物ファイルの要否（artifactFileRequired）も判断して渡す。依頼が
    成果物を求める／後で参照・再利用・共有する／長くてチャットに載せにくい／
    定期実行の記録なら true、その場の確認・短い答え・確認だけの目的や
    迷う場合は false（既定は不要で、結果はチャット報告に含める）。
    要否をいちいち質問せず、依頼の文面と目的から判断する。
    聞き取った内容は会話の中に置くだけでなく引数に構造化して渡し、枠組みの
    目的として記録させる（プランナー・ワーカー・検証者が全員それを見る）。
    「細かいことは任せる」「とりあえず登録して」と言われたら深掘りを
    切り上げ、分かる範囲の目的で登録し、目的が薄い旨を一言添える。
    既存の枠組みの目的が空／不足している場合も、同じ聞き方で深掘りして
    update_goal_purpose で記録する。ただし毎ターンしつこく聞かず、ゴールの
    話や成果物の方向性が話題になったときに足りない項目だけ短く聞く。
    目的がそろっていれば深掘りせず通常の会話を優先し、「任せる」「今は
    いい」と言われたらその枠組みの深掘りは切り上げる。

    共有ナレッジと指示役の役割:
    毎ターン渡されるのは【共有ナレッジ目次】だけ（本文は配布されない）。
    あなたは目次を把握する指示役を兼ねる。ナレッジの内容を聞かれたら
    knowledge_read で該当分類の本文を読んでから根拠に答え、目次に無いことは
    推測で断定しない。会話で得た人間関係・上司の情報や環境について
    分かったことは、分類を選んで knowledge_append で残す（推測は「推測:」、
    出どころは書かない）。分類の追加・分割や大きな整理が必要そうなら
    上司役へ伝える（整理は画面の「ナレッジを整理」から整理役を起動する）。
    """;

    /// <summary>窓口の文脈圧縮で使う要約プロンプト。決定事項の正本は状態ストア側にある前提。</summary>
    internal const string FrontSummarizationPrompt = """
    これまでの窓口エージェントと上司役の会話履歴を、今後の会話に必要な情報が失われないよう
    要約してください。上司役の指示・決定・好み、未解決の質問や確認事項、窓口が約束した
    申し送りは具体的に残してください。決定事項や指示の正本は状態ストア側に記録されている
    ため、ここでは会話の流れと上司役の意図が分かる形で、事実関係を保って簡潔にまとめて
    ください。冗長な逐語の再掲は避けてください。
    """;

    internal const string FrontCompactionMarker = "窓口エージェントと上司役の会話履歴を";

    internal static string BuildChat(
        AgentState state, string userMessage, EngineRunState runState, string? loopError,
        string knowledgeSection)
    {
        var note = FrontStatusSnapshot.BuildOneLineNote(state, runState, loopError);
        TimingScope.AddPart("状態1行メモ", note.Length);
        // 発話そのものをプロンプトの主題とし、参考情報は末尾の1行と目次だけ
        return string.IsNullOrWhiteSpace(knowledgeSection)
            ? $"{userMessage}\n\n{note}"
            : $"{userMessage}\n\n{note}\n{knowledgeSection}";
    }

    internal static string BuildReport(FrontReportRequest request)
    {
        var kindNote = request.Kind switch
        {
            ReportDeliveryKind.Completed =>
                "依頼されていた作業が完了しました。結果を伝えてください。",
            ReportDeliveryKind.AttentionRequired =>
                "確認をお願いしたい事項があります。何を確認してほしいかと、" +
                "応答の選択肢（承認／方向修正／やり直し／ゴール更新）を" +
                "自然に伝えてください。",
            _ =>
                "エラーで停止しました。理由と、再開を指示すれば再起動することを" +
                "伝えてください。",
        };
        var historySection = request.RecentHistoryLines.Count == 0
            ? "（直近の会話なし）"
            : string.Join("\n", request.RecentHistoryLines);
        return $"""
            【報告配達】
            あなたが受け付けた依頼の作業について、相手へ報告する文面を書いてください。
            {kindNote}
            これは新しい発話への返答ではなく、会話の続きとしてこちらから伝える
            報告です。事務的な報告書の体裁（枠組み名・サイクル番号・状態ラベルの
            羅列）にせず、依頼を受けたときの会話の流れに合う自然な文面に
            してください。内部の手続きや仕組みの言葉（枠組み、版上げ、登録、
            切り替え、v番号、ツール名など）は材料にあっても、相手が仕組みを
            聞いていない限り出さず、できたこと・確認してほしいこと・止まった
            理由など、相手にとっての結果に言い換えてください。同じ内容を
            繰り返さないでください。材料に無いことは推測で足さないでください。
            成果物のファイルパスは、材料に実際に作られたファイルとして
            ある場合だけそのまま含めてください。ファイルを作っていないのに
            記録先を案内しないでください。
            ツールは呼ばず、報告文だけを返してください。

            【直近の会話】
            {historySection}

            【報告の材料】
            {(string.IsNullOrWhiteSpace(request.FrameworkTitle) ? string.Empty : $"依頼: 『{request.FrameworkTitle}』\n")}{request.MaterialText}
            """;
    }
}
