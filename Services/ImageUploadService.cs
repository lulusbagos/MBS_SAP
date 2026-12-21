using Microsoft.AspNetCore.Http;
using SkiaSharp;
using System;
using System.IO;
using System.Threading.Tasks;

namespace MBS_SAP.Services
{
    public class ImageUploadService
    {
        private readonly string _basePath = @"C:\MinePermitFiles\MBS";

        public async Task<string?> UploadAndCompressImageAsync(IFormFile? file, string category, string prefix = "")
        {
            var check = FileUploadValidator.ValidateImageOrDocument(file);
            if (!check.IsValid || file == null) return null;

            var safeCategory = FileUploadValidator.SanitizeSegment(category);
            var monthFolder = DateTime.Now.ToString("yyyy-MM");
            var uploadsFolder = FileUploadValidator.EnsureSafePath(_basePath, safeCategory, monthFolder);

            if (!Directory.Exists(uploadsFolder))
            {
                Directory.CreateDirectory(uploadsFolder);
            }

            if (check.IsImage)
            {
                var uniqueFileName = FileUploadValidator.CreateSafeFileName(".jpg", prefix);
                var filePath = FileUploadValidator.EnsureSafePath(uploadsFolder, uniqueFileName);

                try
                {
                    using var stream = file.OpenReadStream();
                    using var original = SKBitmap.Decode(stream);
                    if (original == null) return null;

                    SKBitmap toEncode = original;
                    SKBitmap? resized = null;
                    if (original.Width > 1280)
                    {
                        var newHeight = Math.Max(1, (int)(original.Height * (1280.0 / original.Width)));
                        resized = original.Resize(new SKImageInfo(1280, newHeight), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                        if (resized != null) toEncode = resized;
                    }

                    using (resized)
                    using (var image = SKImage.FromBitmap(toEncode))
                    using (var data = image.Encode(SKEncodedImageFormat.Jpeg, 75))
                    using (var outStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        data.SaveTo(outStream);
                    }
                }
                catch
                {
                    // Fallback: copy validated image bytes safely with its validated extension
                    uniqueFileName = FileUploadValidator.CreateSafeFileName(check.Extension, prefix);
                    var fallbackPath = FileUploadValidator.EnsureSafePath(uploadsFolder, uniqueFileName);
                    using var fileStream = new FileStream(fallbackPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    await file.CopyToAsync(fileStream);
                }

                return $"/uploads/{safeCategory}/{monthFolder}/{uniqueFileName}";
            }
            else
            {
                var uniqueFileName = FileUploadValidator.CreateSafeFileName(check.Extension, prefix);
                var filePath = FileUploadValidator.EnsureSafePath(uploadsFolder, uniqueFileName);
                using (var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await file.CopyToAsync(fileStream);
                }
                return $"/uploads/{safeCategory}/{monthFolder}/{uniqueFileName}";
            }
        }

        /// <summary>
        /// Khusus Banner Informasi & Berita Keselamatan Mobile:
        /// Otomatis memformat & memotong (crop) gambar dengan rasio 16:9 (1280x720) centered,
        /// agar tampilan di banner carousel & kartu mobile selalu presisi, proporsional, dan tidak terdistorsi.
        /// </summary>
        public async Task<string?> UploadBannerImageAsync(IFormFile? file, string prefix = "bnr")
        {
            var check = FileUploadValidator.ValidateImage(file);
            if (!check.IsValid || file == null) return null;

            var monthFolder = DateTime.Now.ToString("yyyy-MM");
            var uploadsFolder = FileUploadValidator.EnsureSafePath(_basePath, "banners", monthFolder);

            if (!Directory.Exists(uploadsFolder))
            {
                Directory.CreateDirectory(uploadsFolder);
            }

            var safePrefix = string.IsNullOrEmpty(prefix) ? "bnr" : prefix;
            var uniqueFileName = FileUploadValidator.CreateSafeFileName(".jpg", $"{safePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}");
            var filePath = FileUploadValidator.EnsureSafePath(uploadsFolder, uniqueFileName);

            try
            {
                using var stream = file.OpenReadStream();
                using var original = SKBitmap.Decode(stream);
                if (original == null) return null;

                const int targetW = 1280;
                const int targetH = 720;
                double scale = Math.Max((double)targetW / original.Width, (double)targetH / original.Height);
                int scaledW = Math.Max(targetW, (int)Math.Ceiling(original.Width * scale));
                int scaledH = Math.Max(targetH, (int)Math.Ceiling(original.Height * scale));

                using var scaled = original.Resize(new SKImageInfo(scaledW, scaledH), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (scaled == null) return null;

                int cropX = Math.Max(0, (scaledW - targetW) / 2);
                int cropY = Math.Max(0, (scaledH - targetH) / 2);
                var cropRect = new SKRectI(cropX, cropY, cropX + targetW, cropY + targetH);

                using var cropped = new SKBitmap(targetW, targetH);
                scaled.ExtractSubset(cropped, cropRect);

                using var image = SKImage.FromBitmap(cropped);
                using var data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
                using var outStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
                data.SaveTo(outStream);
            }
            catch
            {
                uniqueFileName = FileUploadValidator.CreateSafeFileName(check.Extension, safePrefix);
                var fallbackPath = FileUploadValidator.EnsureSafePath(uploadsFolder, uniqueFileName);
                using var fileStream = new FileStream(fallbackPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await file.CopyToAsync(fileStream);
            }

            return $"/uploads/banners/{monthFolder}/{uniqueFileName}";
        }
    }
}
