using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MBS_SAP.Services
{
    /// <summary>
    /// Centralized file upload security validator (OWASP A01/A04):
    /// allowlist extensions, size caps (5 MB images, 10 MB documents),
    /// safe random Guid filenames, and canonical path containment.
    /// </summary>
    public static class FileUploadValidator
    {
        public const long MaxImageBytes = 5 * 1024 * 1024;      // 5 MB
        public const long MaxDocumentBytes = 10 * 1024 * 1024;  // 10 MB

        private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"
        };

        private static readonly HashSet<string> AllowedDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".csv", ".txt"
        };

        public static (bool IsValid, string? Error, string Extension) ValidateImage(IFormFile? file)
        {
            if (file == null || file.Length == 0)
                return (false, "File gambar tidak boleh kosong.", string.Empty);

            if (file.Length > MaxImageBytes)
                return (false, "Ukuran file gambar maksimal 5 MB.", string.Empty);

            var ext = Path.GetExtension(file.FileName ?? string.Empty).ToLowerInvariant();
            if (string.IsNullOrEmpty(ext) || !AllowedImageExtensions.Contains(ext))
                return (false, "Ekstensi file gambar tidak diizinkan.", string.Empty);

            return (true, null, ext);
        }

        public static (bool IsValid, string? Error, string Extension) ValidateDocument(IFormFile? file, params string[]? customAllowedExtensions)
        {
            if (file == null || file.Length == 0)
                return (false, "File dokumen tidak boleh kosong.", string.Empty);

            if (file.Length > MaxDocumentBytes)
                return (false, "Ukuran file dokumen maksimal 10 MB.", string.Empty);

            var ext = Path.GetExtension(file.FileName ?? string.Empty).ToLowerInvariant();
            var allowed = (customAllowedExtensions != null && customAllowedExtensions.Length > 0)
                ? new HashSet<string>(customAllowedExtensions, StringComparer.OrdinalIgnoreCase)
                : AllowedDocumentExtensions;

            if (string.IsNullOrEmpty(ext) || !allowed.Contains(ext))
                return (false, "Ekstensi file dokumen tidak diizinkan.", string.Empty);

            return (true, null, ext);
        }

        public static (bool IsValid, string? Error, string Extension, bool IsImage) ValidateImageOrDocument(IFormFile? file)
        {
            if (file == null || file.Length == 0)
                return (false, "File tidak boleh kosong.", string.Empty, false);

            var ext = Path.GetExtension(file.FileName ?? string.Empty).ToLowerInvariant();
            if (AllowedImageExtensions.Contains(ext))
            {
                if (file.Length > MaxImageBytes)
                    return (false, "Ukuran file gambar maksimal 5 MB.", string.Empty, true);
                return (true, null, ext, true);
            }

            if (AllowedDocumentExtensions.Contains(ext))
            {
                if (file.Length > MaxDocumentBytes)
                    return (false, "Ukuran file dokumen maksimal 10 MB.", string.Empty, false);
                return (true, null, ext, false);
            }

            return (false, "Tipe file tidak diizinkan.", string.Empty, false);
        }

        public static string CreateSafeFileName(string extension, string prefix = "")
        {
            var safePrefix = new string((prefix ?? string.Empty)
                .Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-')
                .ToArray());
            var token = Guid.NewGuid().ToString("N").Substring(0, 12);
            var cleanExt = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
            return string.IsNullOrEmpty(safePrefix)
                ? $"{token}{cleanExt}"
                : $"{safePrefix}_{token}{cleanExt}";
        }

        public static string SanitizeSegment(string segment)
        {
            var cleaned = new string((segment ?? string.Empty)
                .Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-')
                .ToArray());
            if (string.IsNullOrEmpty(cleaned))
                throw new InvalidOperationException("Invalid path segment.");
            return cleaned;
        }

        public static string EnsureSafePath(string baseDirectory, params string[] relativeParts)
        {
            var fullBase = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var combined = baseDirectory;
            foreach (var part in relativeParts)
            {
                if (string.IsNullOrWhiteSpace(part) || part.Contains("..") || part.Contains('/') || part.Contains('\\'))
                    throw new InvalidOperationException("Path traversal detected.");
                combined = Path.Combine(combined, part);
            }

            var fullTarget = Path.GetFullPath(combined);
            if (!fullTarget.StartsWith(fullBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Resolved path escapes base upload directory.");

            return fullTarget;
        }
    }
}
