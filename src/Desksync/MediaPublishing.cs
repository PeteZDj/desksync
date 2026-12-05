using System.Security.Cryptography;
using System.Text.Json;

namespace Desksync;

internal static class MediaPublishing
{
    internal static async Task<bool> ExportRequest(IWin32Window owner, string folder)
    {
        using var picker = new OpenFileDialog
        {
            Title = "Choose creator files for public links",
            InitialDirectory = folder,
            Multiselect = true,
            RestoreDirectory = true
        };
        if (picker.ShowDialog(owner) != DialogResult.OK) return false;

        var files = new List<object>();
        foreach (var selected in picker.FileNames)
        {
            var relative = Path.GetRelativePath(folder, selected).Replace('\\', '/');
            if (relative.Split('/').Any(part => part.StartsWith('.')))
                throw new IOException("Choose ordinary creator files inside your Desksync folder.");
            var source = LocalFiles.Resolve(folder, relative);
            await using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 128 * 1024, useAsync: true);
            var digest = await SHA256.HashDataAsync(stream);
            files.Add(new { path = relative, sha256 = Convert.ToHexStringLower(digest) });
        }

        using var save = new SaveFileDialog
        {
            Title = "Save request for your hosting operator",
            Filter = "Publishing request (*.json)|*.json",
            FileName = "desksync-publish-request.json",
            RestoreDirectory = true
        };
        if (save.ShowDialog(owner) != DialogResult.OK) return false;
        var request = JsonSerializer.Serialize(new { files }, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(save.FileName, request);
        return true;
    }
}
