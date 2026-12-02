using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Namines.Infrastructure.Services;

/// <summary>
/// Zip arşivi girdileri ve HTTP indirme dosya adları için ortak yol/isim temizleyici.
/// Şema veya tablo adlarından türeyen arşiv girdilerinde path traversal (<c>../</c>),
/// kök dizin kaçışı ve kontrol karakterlerini engeller (<c>docs/last-review/01</c> #6).
/// </summary>
public static class ArchivePathSanitizer
{
    private static readonly char[] InvalidNameChars =
        Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':' }).Distinct().ToArray();

    /// <summary>
    /// Arşiv içindeki göreli dosya yolunu doğrular ve normalize eder (`/` ayırıcılarıyla).
    /// <c>..</c>, boş segment, sürücü harfi, mutlak yol veya kontrol karakteri içeriyorsa fırlatır.
    /// </summary>
    public static string SanitizeEntryPath(string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath))
            throw new ArgumentException("Archive entry path cannot be empty.", nameof(entryPath));

        if (entryPath.Any(c => c == '\0' || char.IsControl(c)))
            throw new ArgumentException("Archive entry path contains invalid control characters.", nameof(entryPath));

        var trimmed = entryPath.Trim();
        if (trimmed.StartsWith('/') || trimmed.StartsWith('\\') ||
            (trimmed.Length >= 2 && trimmed[1] == ':'))
        {
            throw new ArgumentException($"Archive entry path '{trimmed}' must be relative.", nameof(entryPath));
        }

        var segments = trimmed.Replace('\\', '/').Split('/');
        foreach (var seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg) || seg == "." || seg == "..")
                throw new ArgumentException($"Archive entry path '{trimmed}' contains an invalid traversal segment.", nameof(entryPath));

            if (seg.IndexOfAny(InvalidNameChars) >= 0)
                throw new ArgumentException($"Archive entry path segment '{seg}' contains invalid characters.", nameof(entryPath));
        }

        return string.Join('/', segments);
    }

    /// <summary>
    /// Kullanıcı şema/tablo adından tek bir güvenli dosya veya sınıf dosya adı segmenti üretir
    /// (`..`, `/`, `\`, kontrol karakterleri alt çizgiyle nötrlenir).
    /// </summary>
    public static string SafeFileSegment(string? rawName, string fallback = "item")
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return fallback;

        var sb = new StringBuilder(rawName.Length);
        foreach (var ch in rawName.Trim())
        {
            if (char.IsControl(ch) || Array.IndexOf(InvalidNameChars, ch) >= 0)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim('.', ' ');
        while (cleaned.Contains("..", StringComparison.Ordinal))
            cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal);

        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }
}
