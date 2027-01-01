using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.FrontDesk;

internal static class DummyFrontReportHandler
{
    /// <summary>
    /// 報告配達文のダミー生成（Issue #38）。本物の窓口は会話文脈から文面を
    /// 書くが、ダミーは会話文脈に寄せた定型文で材料をそのまま伝える。
    /// </summary>
    internal static Task<FrontDeskReply?> ReportAsync(
        FrontReportRequest request, CancellationToken cancellationToken)
    {
        var opening = request.Kind switch
        {
            ReportDeliveryKind.Completed => "依頼の作業が終わりました。",
            ReportDeliveryKind.AttentionRequired =>
                "確認をお願いしたいことがあります。" +
                "承認／方向修正／やり直し／ゴール更新のどれで進めるか教えてください。",
            _ => "エラーで止まってしまいました。再開を指示してもらえれば再起動します。",
        };
        var material = StripDeliveryHeadline(request.Kind, request.MaterialText);
        var title = string.IsNullOrWhiteSpace(request.FrameworkTitle)
            ? string.Empty
            : $"『{request.FrameworkTitle}』について、";
        var text = string.IsNullOrWhiteSpace(material)
            ? $"{title}{opening}"
            : $"{title}{opening}\n{material}";
        return Task.FromResult<FrontDeskReply?>(
            new FrontDeskReply(text, TokenUsage.Zero));
    }

    /// <summary>
    /// 配達材料の先頭にある見出しを取り除く。ダミーの冒頭文と材料の見出しが
    /// 同じ内容を繰り返さないようにするため。本文の改行や字下げは保つ。
    /// </summary>
    private static string StripDeliveryHeadline(
        ReportDeliveryKind kind, string materialText)
    {
        var material = (materialText ?? string.Empty).Trim();
        if (kind == ReportDeliveryKind.LoopError)
        {
            const string prefix = "エラーで止まってしまいました。理由は";
            const string suffix = "再開を指示してもらえれば再起動します";
            if (material.StartsWith(prefix, StringComparison.Ordinal))
            {
                var reason = material[prefix.Length..];
                var suffixIndex = reason.IndexOf(suffix, StringComparison.Ordinal);
                if (suffixIndex >= 0)
                {
                    reason = reason[..suffixIndex].Trim();
                }
                return reason.Length == 0 ? string.Empty : $"理由は{reason}";
            }
            return material;
        }

        string[] headlines =
        {
            "依頼の作業が完了しました。",
            "定時実行の今回分が完了しました。",
            "確認をお願いしたい事項があります。",
        };
        foreach (var headline in headlines)
        {
            if (material.StartsWith(headline, StringComparison.Ordinal))
            {
                return material[headline.Length..].TrimStart('\r', '\n');
            }
        }
        return material;
    }
}
