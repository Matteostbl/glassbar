using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace GlassBar.Host;

internal static class AppUpdates
{
    internal const uint QuitForUpdate = 0x8000 + 501;
    internal static readonly Version Current = new(typeof(Program).Assembly.GetName().Version!.ToString(3));
    private const string Repo = "Matteostbl/glassbar";
    private const string Installer = "GlassBar-Setup.exe";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(5) };
    private static int busy;
    private static nint window;
    private static Version? skipped;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string message, string title, uint flags);

    private static int Show(string text, uint flags = 0x40) =>
        MessageBoxW(0, text, "GlassBar · Mises à jour", 0x10000 | flags);

    internal static async Task MonitorAsync(nint hwnd)
    {
        window = hwnd;
        Client.DefaultRequestHeaders.UserAgent.ParseAdd($"GlassBar/{Current}");
        await Task.Delay(TimeSpan.FromSeconds(15));
        while (true)
        {
            await CheckAsync(false);
            await Task.Delay(TimeSpan.FromHours(6));
        }
    }

    internal static async Task CheckAsync(bool manual)
    {
        if (Interlocked.Exchange(ref busy, 1) != 0)
        {
            if (manual) Show("Une vérification ou un téléchargement est déjà en cours.");
            return;
        }
        bool accepted = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var doc = JsonDocument.Parse(await Client.GetStringAsync(
                $"https://api.github.com/repos/{Repo}/releases/latest", timeout.Token));
            var release = doc.RootElement;
            string tag = release.GetProperty("tag_name").GetString()!;
            if (!tag.StartsWith('v') || !Version.TryParse(tag[1..], out var next) ||
                tag != $"v{next.ToString(3)}") throw new InvalidDataException();
            if (next <= Current)
            {
                if (manual) Show($"GlassBar {Current} est à jour.");
                return;
            }
            if (!manual && skipped == next) return;
            var asset = release.GetProperty("assets").EnumerateArray()
                .Single(x => x.GetProperty("name").GetString() == Installer);
            var digest = asset.GetProperty("digest").GetString();
            var size = asset.GetProperty("size").GetInt64();
            if (size is <= 0 or > 300_000_000 || digest?.StartsWith("sha256:") != true)
                throw new InvalidDataException();
            if (Show($"GlassBar {next} est disponible ({size / 1_000_000} Mo).\n\nTélécharger et installer maintenant ? GlassBar redémarrera automatiquement.", 0x24) != 6)
            {
                skipped = next;
                return;
            }
            accepted = true;
            var directory = Directory.CreateTempSubdirectory("GlassBar-");
            var file = Path.Combine(directory.FullName, Installer);
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                using var response = await Client.GetAsync(
                    $"https://github.com/{Repo}/releases/download/{tag}/{Installer}",
                    HttpCompletionOption.ResponseHeadersRead, limit.Token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength != size) throw new InvalidDataException();
                await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    await response.Content.CopyToAsync(stream, limit.Token);
                    stream.Position = 0;
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, limit.Token));
                    if (stream.Length != size || !hash.Equals(digest[7..], StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException();
                }
                using var process = Process.Start(new ProcessStartInfo(file, "/SILENT /NORESTART /UPDATE=1")
                    { UseShellExecute = true }) ?? throw new InvalidOperationException();
                if (!HostWin32.PostMessageW(window, QuitForUpdate, 0, 0))
                    throw new InvalidOperationException();
            }
            catch
            {
                try { File.Delete(file); directory.Delete(); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            if (manual || accepted)
                Show("Impossible de vérifier ou d’installer la mise à jour. Réessaie depuis les réglages.", 0x30);
        }
        finally { Volatile.Write(ref busy, 0); }
    }
}
