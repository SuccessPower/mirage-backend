using System.Net;

namespace Mirage.Infrastructure.Email;

internal static class UnsubscribeNotice
{
    public static string Html(string unsubscribeUrl) => $"""
        <p style="margin:14px 0 0;font-family:-apple-system,'Helvetica Neue',Helvetica,Arial,sans-serif;font-size:12px;line-height:1.6;color:#8C84A0;">
          You're receiving this because you have a Mirage account.
          <a href="{WebUtility.HtmlEncode(unsubscribeUrl)}" style="color:#C6B6FF;text-decoration:underline;">Unsubscribe from these emails</a>
        </p>
        """;

    // For templates that don't get the shared footer: a centred block just before </body>.
    public static string AppendToBody(string html, string unsubscribeUrl)
    {
        var bodyEnd = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        var block = $"""<table role="presentation" width="100%" cellpadding="0" cellspacing="0"><tr><td align="center" style="padding:0 16px 28px;">{Html(unsubscribeUrl)}</td></tr></table>""";
        return bodyEnd < 0 ? html + block : html.Insert(bodyEnd, block);
    }
}
