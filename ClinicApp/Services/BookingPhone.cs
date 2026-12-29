namespace ClinicApp.Services;

public static class BookingPhone
{
    public static string? Format(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var text = input.Trim();
        if (text.Any(c => !(c >= '0' && c <= '9') && !"+ ()-.".Contains(c))) return null;
        var digits = new string(text.Where(c => c >= '0' && c <= '9').ToArray());
        if (text.StartsWith("+"))
        {
            if (text.Count(c => c == '+') != 1 || digits.Length < 8 || digits.Length > 15 || digits[0] == '0') return null;
            return "+" + digits;
        }
        if (text.Contains('+')) return null;
        if (digits.Length == 10 && digits[0] >= '6') return "+91" + digits;
        return null;
    }
}
