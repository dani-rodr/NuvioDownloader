namespace NuvioDownloader.Web.Configuration;

public static class AdminLoginSecurity
{
    public static string GetSafeReturnUrl(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)
            || candidate[0] != '/'
            || candidate.StartsWith("//", StringComparison.Ordinal)
            || candidate.Contains('\\')
            || candidate.Contains("%2f", StringComparison.OrdinalIgnoreCase)
            || candidate.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            || candidate.Any(char.IsControl))
        {
            return "/";
        }

        return candidate;
    }
}
