using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Desksync;

internal sealed record DeployJob(string Id, string Project, string Version, string Mode, string Commit,
    string State, string Message, string CheckedUtc, string Detail);
internal sealed record DeploySnapshot(bool Configured, DeployJob[] Jobs, int Unverified);

internal static class DeployReceipts
{
    internal static DeploySnapshot Read(string folder)
    {
        var personal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Afrosoftware", "DesksyncDeploy", "receipt-public.pem");
        var machine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "DeskSyncDeploy", "receipt-public.pem");
        var key = File.Exists(personal) ? personal : machine;
        if (!File.Exists(key)) return new(false, [], 0);
        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(File.ReadAllText(key));
            if (rsa.KeySize < 2048) return new(false, [], 0);
            var directory = LocalFiles.Resolve(folder, "IIS Handoff/DeskSync Deploy/Test/Receipts", false);
            if (!Directory.Exists(directory)) return new(true, [], 0);
            var jobs = new List<DeployJob>();
            var rejected = 0;
            var files = new DirectoryInfo(directory).EnumerateFiles("*.json")
                .OrderByDescending(file => file.LastWriteTimeUtc).Take(100);
            foreach (var file in files)
            {
                try
                {
                    var id = Path.GetFileNameWithoutExtension(file.Name);
                    if (!Regex.IsMatch(id, "^[a-f0-9]{32}$") || file.Length > 65536 ||
                        (file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Invalid receipt file.");
                    using var envelope = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
                    var payload = Convert.FromBase64String(Text(envelope.RootElement, "payload"));
                    var signature = Convert.FromBase64String(Text(envelope.RootElement, "signature"));
                    if (!rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                        throw new CryptographicException("Invalid receipt signature.");
                    using var document = JsonDocument.Parse(payload);
                    var entry = document.RootElement;
                    if (Text(entry, "kind") != "desksync-deploy-receipt" || Text(entry, "id") != id ||
                        !entry.TryGetProperty("schema", out var schema) || schema.GetInt32() != 1)
                        throw new IOException("Invalid receipt.");
                    jobs.Add(new(id, Text(entry, "project"), Text(entry, "version"), Text(entry, "mode"),
                        Text(entry, "commit"), Text(entry, "state"), Text(entry, "message"), Text(entry, "checkedUtc"),
                        Regex.Replace(Text(entry, "detail"), @"\x1B?\[[0-9;]+m", "")));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or
                    JsonException or FormatException or InvalidOperationException)
                {
                    rejected++;
                }
            }
            return new(true, jobs.OrderByDescending(job => job.CheckedUtc, StringComparer.Ordinal).ToArray(), rejected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException)
        {
            return new(false, [], 0);
        }
    }

    private static string Text(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
