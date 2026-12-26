namespace EstirahaLibraryCopier.Core.Models;

/// <summary>
/// Redacted diagnostic summary produced when inspecting an unknown portal such as http://30.10.10.10/.
/// Never includes passwords, tokens, or cookie values.
/// </summary>
public sealed class PortalInspectionResult
{
    public string RequestedUrl { get; set; } = string.Empty;
    public string FinalUrl { get; set; } = string.Empty;
    public bool IsReachable { get; set; }
    public int? HttpStatusCode { get; set; }
    public string StatusReason { get; set; } = string.Empty;
    public string ServerHeader { get; set; } = string.Empty;
    public string PoweredByHeader { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public string WwwAuthenticateHeader { get; set; } = string.Empty;
    public string PageTitle { get; set; } = string.Empty;

    public bool RequiresLoginForm { get; set; }
    public bool LooksLikeDirectoryIndex { get; set; }
    public bool LooksLikeSpaApp { get; set; }
    public string DetectedPlatformHint { get; set; } = "غير محدد";

    public List<string> RedirectChain { get; set; } = [];
    public List<string> SetCookieNames { get; set; } = [];
    public List<string> SampleDiscoveredLinks { get; set; } = [];
    public string ErrorDetail { get; set; } = string.Empty;
    public string RecommendedNextStepArabic { get; set; } = string.Empty;

    public string ToSafeDiagnosticReport()
    {
        var lines = new List<string>
        {
            "=== تقرير فحص البوابة (بدون كلمات مرور أو كوكيز) ===",
            $"العنوان المطلوب: {RequestedUrl}",
            $"العنوان النهائي: {FinalUrl}",
            $"إمكانية الوصول: {(IsReachable ? "متاح" : "غير متاح")}",
            $"رمز الاستجابة HTTP: {(HttpStatusCode.HasValue ? $"{HttpStatusCode} {StatusReason}" : "غير متوفر")}",
            $"ترويسة Server: {(string.IsNullOrWhiteSpace(ServerHeader) ? "(غير مذكورة)" : ServerHeader)}",
            $"ترويسة X-Powered-By: {(string.IsNullOrWhiteSpace(PoweredByHeader) ? "(غير مذكورة)" : PoweredByHeader)}",
            $"نوع المحتوى Content-Type: {(string.IsNullOrWhiteSpace(ContentType) ? "(غير محدد)" : ContentType)}",
            $"ترويسة WWW-Authenticate: {(string.IsNullOrWhiteSpace(WwwAuthenticateHeader) ? "(لا يوجد)" : WwwAuthenticateHeader)}",
            $"عنوان الصفحة <title>: {(string.IsNullOrWhiteSpace(PageTitle) ? "(لا يوجد)" : PageTitle)}",
            $"نموذج تسجيل دخول مكتشف: {(RequiresLoginForm ? "نعم" : "لا")}",
            $"فهرس مجلدات HTTP قياسي: {(LooksLikeDirectoryIndex ? "نعم" : "لا")}",
            $"تطبيق ويب SPA (JavaScript): {(LooksLikeSpaApp ? "نعم" : "لا")}",
            $"تلميح المنصة: {DetectedPlatformHint}"
        };

        if (RedirectChain.Count > 0)
        {
            lines.Add($"سلسلة إعادة التوجيه: {string.Join(" -> ", RedirectChain)}");
        }

        if (SetCookieNames.Count > 0)
        {
            lines.Add($"أسماء الكوكيز (بدون قيم): {string.Join(", ", SetCookieNames)}");
        }

        if (SampleDiscoveredLinks.Count > 0)
        {
            lines.Add("عينة روابط مكتشفة:");
            foreach (var link in SampleDiscoveredLinks.Take(10))
            {
                lines.Add($"  - {link}");
            }
        }

        if (!string.IsNullOrWhiteSpace(ErrorDetail))
        {
            lines.Add($"تفاصيل الخطأ: {ErrorDetail}");
        }

        if (!string.IsNullOrWhiteSpace(RecommendedNextStepArabic))
        {
            lines.Add($"الخطوة المقترحة: {RecommendedNextStepArabic}");
        }

        return string.Join(Environment.NewLine, lines);
    }
}
