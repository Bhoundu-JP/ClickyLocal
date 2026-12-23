using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ClickyLocal;

// Keys and tokens are encrypted for this Windows user only (DPAPI).
public static class Secret
{
    public static string Protect(string? value) => string.IsNullOrWhiteSpace(value) ? "" :
        Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(value.Trim()), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try { return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(stored), null, System.Security.Cryptography.DataProtectionScope.CurrentUser)); }
        catch { return ""; }
    }
}

// Hides secrets before any text reaches a model, the log or memory.
// The key, one-time-code, labelled-value and card patterns are adapted from Open Ultron, src/ultron/server/ultron_safety.py (Apache 2.0).
// The Aadhaar and PAN formats are ClickyLocal's own.
public static class Redactor
{
    public sealed record Span(int Start, int Length, string Label);

    const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    const RegexOptions C = RegexOptions.Compiled;

    const string Label = @"(?:password|passcode|passwd|pwd|pin|secret|api[ _-]?key|access[ _-]?token|auth[ _-]?token)";
    const string Code = @"(?:otp|one[- ]time|verification|security|login|sign[- ]?in|confirmation)";

    // (pattern, label, group that holds the secret; 0 = the whole match)
    static readonly (Regex rx, string label, int group)[] Patterns =
    {
        (new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|$)", C), "KEY", 0),
        (new Regex(@"\b(?:sk|rk|pk)-[A-Za-z0-9_-]{16,}", C), "API_KEY", 0),
        (new Regex(@"\bnvapi-[A-Za-z0-9_-]{20,}", C), "API_KEY", 0),
        (new Regex(@"\brm-[A-Za-z0-9_-]{16,}", C), "API_KEY", 0),
        (new Regex(@"\b(?:ghp|gho|ghu|ghs|github_pat)_[A-Za-z0-9_]{20,}", C), "API_KEY", 0),
        (new Regex(@"\bAKIA[0-9A-Z]{16}\b", C), "API_KEY", 0),
        (new Regex(@"\bAIza[0-9A-Za-z_-]{35}\b", C), "API_KEY", 0),
        (new Regex(@"\bGOCSPX-[A-Za-z0-9_-]{20,}", C), "API_KEY", 0),
        (new Regex(@"\bxox[abpr]-[A-Za-z0-9-]{10,}", C), "TOKEN", 0),
        (new Regex(@"\b\d{8,10}:AA[A-Za-z0-9_-]{30,}", C), "TOKEN", 0),
        (new Regex(@"\b[MNO][A-Za-z0-9_-]{22,27}\.[A-Za-z0-9_-]{6}\.[A-Za-z0-9_-]{27,40}", C), "TOKEN", 0), // Discord bot token
        (new Regex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}", C), "TOKEN", 0),
        (new Regex(@"\bbearer\s+([A-Za-z0-9._~+/=-]{12,})", I), "TOKEN", 1),
        (new Regex(@"\b(?:cvv2?|cvc2?)\b(?:\s*(?:is|:|=|-)\s*|\s+)(\d{3,4})\b", I), "CVV", 1),
        // "password: hunter2", "api key = abc"
        (new Regex(@"\b" + Label + @"\b\s*[:=]\s*(\S+)", I), "PASSWORD", 1),
        // "PIN is 4821": after "is", only a value with a digit or symbol counts, so "my password is wrong" stays readable.
        (new Regex(@"\b" + Label + @"\b\s+is\s+(?=\S*[\d!@#$%^&*_])(\S+)", I), "PASSWORD", 1),
        (new Regex(@"\b" + Code + @"\b[^.\n\d]{0,40}?\b(\d{4,8})\b", I), "OTP", 1),
        (new Regex(@"\b(\d{4,8})\b\s+is\s+(?:your|the)\s+" + Code, I), "OTP", 1),
        (new Regex(@"\b(?:aadhaar|aadhar|uidai)\b\D{0,20}(\d{4}[ -]?\d{4}[ -]?\d{4})\b", I), "AADHAAR", 1),
        (new Regex(@"\b[A-Z]{3}[ABCFGHJLPT][A-Z]\d{4}[A-Z]\b", C), "PAN", 0),
        (new Regex(@"\bpan\b(?:\s*(?:no\.?|number|card))?\s*(?:is|:|=|-)?\s*([a-z]{5}\d{4}[a-z])\b", I), "PAN", 1),
    };

    static readonly Regex CardRx = new(@"\b(?:\d[ -]?){12,18}\d\b", C);
    static readonly Regex AadhaarRx = new(@"\b[2-9]\d{3}[ -]?\d{4}[ -]?\d{4}\b", C);

    static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());

    static bool Luhn(string digits)
    {
        int total = 0; bool alt = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i] - '0';
            if (alt) d = d * 2 > 9 ? d * 2 - 9 : d * 2;
            total += d; alt = !alt;
        }
        return total % 10 == 0;
    }

    // Aadhaar numbers end in a Verhoeff check digit, so ordinary 12-digit numbers are mostly left alone.
    static readonly int[,] Mult =
    {
        {0,1,2,3,4,5,6,7,8,9},{1,2,3,4,0,6,7,8,9,5},{2,3,4,0,1,7,8,9,5,6},{3,4,0,1,2,8,9,5,6,7},{4,0,1,2,3,9,5,6,7,8},
        {5,9,8,7,6,0,4,3,2,1},{6,5,9,8,7,1,0,4,3,2},{7,6,5,9,8,2,1,0,4,3},{8,7,6,5,9,3,2,1,0,4},{9,8,7,6,5,4,3,2,1,0}
    };
    static readonly int[,] Perm =
    {
        {0,1,2,3,4,5,6,7,8,9},{1,5,7,6,2,8,3,0,9,4},{5,8,0,3,7,9,6,1,4,2},{8,9,1,6,0,4,3,5,2,7},
        {9,4,5,3,1,2,6,8,7,0},{4,2,8,6,5,7,3,9,0,1},{2,7,9,3,8,0,6,4,1,5},{7,0,4,6,9,1,3,2,5,8}
    };
    static bool Verhoeff(string digits)
    {
        int c = 0;
        for (int i = 0; i < digits.Length; i++) c = Mult[c, Perm[i % 8, digits[digits.Length - 1 - i] - '0']];
        return c == 0;
    }

    // Every secret in the text, without overlaps, in order. Also used to black out screenshots.
    public static List<Span> Find(string text)
    {
        var found = new List<Span>();
        if (string.IsNullOrEmpty(text)) return found;
        void Add(int start, int length, string label)
        {
            if (length > 0 && !found.Any(f => start < f.Start + f.Length && f.Start < start + length)) found.Add(new Span(start, length, label));
        }
        foreach (var (rx, label, group) in Patterns)
            foreach (Match m in rx.Matches(text))
            {
                var g = m.Groups[group];
                if (g.Value.StartsWith("[REDACTED_", StringComparison.Ordinal)) continue;
                Add(g.Index, g.Length, label);
            }
        foreach (Match m in CardRx.Matches(text))
        {
            var d = Digits(m.Value);
            if (d.Length is >= 13 and <= 19 && Luhn(d)) Add(m.Index, m.Length, "CARD");
        }
        foreach (Match m in AadhaarRx.Matches(text))
            if (Verhoeff(Digits(m.Value))) Add(m.Index, m.Length, "AADHAAR");
        return found.OrderBy(f => f.Start).ToList();
    }

    public static string Clean(string text, out int count)
    {
        var spans = Find(text);
        count = spans.Count;
        if (count == 0) return text;
        var sb = new System.Text.StringBuilder(text);
        for (int i = spans.Count - 1; i >= 0; i--)
        {
            sb.Remove(spans[i].Start, spans[i].Length);
            sb.Insert(spans[i].Start, "[REDACTED_" + spans[i].Label + "]");
        }
        return sb.ToString();
    }

    public static string Clean(string text) => Clean(text, out _);

    // A copy of a model request with every message cleaned. Also keeps the user's name off online services when asked.
    public static JsonObject Request(Settings s, JsonObject body)
    {
        var copy = (JsonObject)body.DeepClone();
        int total = 0;
        bool hideName = s.HideNameOnline && s.IsOnline && s.UserName.Trim().Length > 1;
        if (copy["messages"] is JsonArray messages)
            foreach (var m in messages.OfType<JsonObject>())
            {
                if (m["content"] is not JsonValue v || !v.TryGetValue<string>(out var content)) continue;
                var changed = content;
                if (s.RedactSecrets) { changed = Clean(changed, out var n); total += n; }
                if (hideName) changed = Regex.Replace(changed, @"\b" + Regex.Escape(s.UserName.Trim()) + @"\b", "the user", RegexOptions.IgnoreCase);
                if (changed != content) m["content"] = changed;
            }
        if (total > 0) Log.Write(s, $"redacted {total} secret(s) before sending to the model");
        return copy;
    }
}

// The debug log. Everything written here is redacted first.
public static class Log
{
    public static string PathFile => Path.Combine(Settings.Folder, "debug.log");

    public static void Write(Settings s, string line)
    {
        if (!s.DebugLog) return;
        try { File.AppendAllText(PathFile, $"{DateTime.Now:T} {Redactor.Clean(line)}\n"); } catch { }
    }
}
