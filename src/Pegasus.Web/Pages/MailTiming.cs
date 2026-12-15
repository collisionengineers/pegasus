namespace Pegasus.Web.Pages;

internal static class MailTiming
{
    internal static bool Requested(HttpRequest request, out string? time)
    {
        time = null;
        if (!request.HasFormContentType)
            return false;
        time = request.Form["sendAt"].ToString();
        var choice = request.Form["sendTiming"].ToString();
        if (choice == "later")
            return true;
        if (choice is not ("" or "now") || time.Length != 0)
            throw new ArgumentException("Choose a future time (UK time).");
        return false;
    }
}
