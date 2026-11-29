using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using PropertyMap.Core.Interfaces;

namespace PropertyMap.Infrastructure.Services;

public class ImageService : IImageService
{
    private readonly string _uploadsRoot;
    private static readonly HashSet<string> AllowedExtensions = [".jpg", ".jpeg", ".png", ".webp"];
    private const long MaxFileSizeBytes = 10 * 1024 * 1024; // 10 MB

    public ImageService(IConfiguration config)
    {
        _uploadsRoot = config["ImageSettings:UploadsRoot"]
            ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "uploads");
    }

    public async Task<List<string>> SaveImagesAsync(IFormFileCollection files, int listingId)
    {
        var dir = Path.Combine(_uploadsRoot, "properties", listingId.ToString());
        Directory.CreateDirectory(dir);

        var urls = new List<string>();
        foreach (var file in files)
        {
            if (file.Length == 0 || file.Length > MaxFileSizeBytes) continue;
            if (!AllowedExtensions.Contains(Path.GetExtension(file.FileName).ToLowerInvariant())) continue;
            // La extensión la pone el cliente: el formato real se decide por el contenido.
            var ext = await DetectImageExtensionAsync(file);
            if (ext is null) continue;

            var fileName = $"{Guid.NewGuid()}{ext}";
            var fullPath = Path.Combine(dir, fileName);

            await using var stream = File.Create(fullPath);
            await file.CopyToAsync(stream);

            urls.Add($"/uploads/properties/{listingId}/{fileName}");
        }

        return urls;
    }

    public Task DeleteImageAsync(string relativeUrl)
    {
        // Solo se borran archivos que estén dentro de la carpeta de uploads.
        if (!relativeUrl.StartsWith("/uploads/", StringComparison.Ordinal))
            return Task.CompletedTask;

        var root = Path.GetFullPath(_uploadsRoot);
        var relative = relativeUrl["/uploads/".Length..].Replace('/', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(root, relative));
        if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return Task.CompletedTask;

        if (File.Exists(fullPath)) File.Delete(fullPath);
        return Task.CompletedTask;
    }

    public Task DeleteAllImagesForListingAsync(int listingId)
    {
        var dir = Path.Combine(_uploadsRoot, "properties", listingId.ToString());
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        return Task.CompletedTask;
    }

    public async Task<string> SaveAvatarAsync(string userId, IFormFile file)
    {
        var declared = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!AllowedExtensions.Contains(declared))
            throw new ArgumentException("Extensión no permitida. Formatos aceptados: jpg, png, webp.");
        if (file.Length == 0 || file.Length > MaxFileSizeBytes)
            throw new ArgumentException("El archivo supera el límite de 10 MB.");
        var ext = await DetectImageExtensionAsync(file)
            ?? throw new ArgumentException("El archivo no es una imagen jpg, png o webp válida.");

        var dir = Path.Combine(_uploadsRoot, "avatars", userId);

        if (Directory.Exists(dir))
            foreach (var existing in Directory.GetFiles(dir))
                File.Delete(existing);

        Directory.CreateDirectory(dir);

        var fileName = $"avatar{ext}";
        var fullPath = Path.Combine(dir, fileName);

        await using var stream = File.Create(fullPath);
        await file.CopyToAsync(stream);

        return $"/uploads/avatars/{userId}/{fileName}";
    }

    /// <summary>
    /// Mira los primeros bytes (magic numbers) y devuelve la extensión del formato real,
    /// o null si no es JPEG, PNG ni WebP.
    /// </summary>
    internal static async Task<string?> DetectImageExtensionAsync(IFormFile file)
    {
        var header = new byte[12];
        await using var stream = file.OpenReadStream();
        var read = 0;
        while (read < header.Length)
        {
            var n = await stream.ReadAsync(header.AsMemory(read));
            if (n == 0) break;
            read += n;
        }

        if (read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return ".jpg";
        if (read >= 8 && header.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return ".png";
        if (read >= 12 && header.AsSpan(0, 4).SequenceEqual("RIFF"u8) && header.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            return ".webp";
        return null;
    }
}
