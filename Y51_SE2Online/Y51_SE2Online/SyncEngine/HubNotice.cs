#nullable enable
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// Hub builds leave the Discord features out. Link Discord shows a message the se2.online admins write; the site signs
/// it with its attestation key, so the plugin shows only text that really came from se2.online, and falls back to the
/// built-in text when the site is unreachable or the signature does not verify.
/// </summary>
internal static class HubNotice
{
    private const string Url = "https://se2.online/api/v1/notice/discord";
    private const string DefaultTitle = "Discord is not available here";
    private const string DefaultText = "The PluginHub build of SE2 Online leaves out Rich Presence and Link Discord. The build from se2.online has them.";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static string Message(string title, string text) => $"Y51_SE2Online notice v1\ndiscord\n{title}\n{text}";

    public static void ShowDiscord() => Task.Run(async () =>
    {
        var (title, text) = await Fetch().ConfigureAwait(false);
        MpMenu.Notice(title, text);
    });

    private static async Task<(string, string)> Fetch()
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            request.Headers.UserAgent.ParseAdd(CommunityClient.UserAgent(MpPlugin.Version));
            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return (DefaultTitle, DefaultText);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            string title = doc.RootElement.GetProperty("title").GetString() ?? "", text = doc.RootElement.GetProperty("text").GetString() ?? "";
            string signature = doc.RootElement.GetProperty("signature").GetString() ?? "";
            bool genuine = title.Length is > 0 and <= 80 && text.Length is > 0 and <= 600
                && P256Ecdsa.VerifySpki(Convert.FromBase64String(BuildTicket.AttestKey), SHA256.HashData(Encoding.UTF8.GetBytes(Message(title, text))), Convert.FromBase64String(signature));
            return genuine ? (title, text) : (DefaultTitle, DefaultText);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException || ex is JsonException || ex is FormatException || ex is KeyNotFoundException || ex is InvalidOperationException || ex is CryptographicException)
        {
            return (DefaultTitle, DefaultText);
        }
    }
}
