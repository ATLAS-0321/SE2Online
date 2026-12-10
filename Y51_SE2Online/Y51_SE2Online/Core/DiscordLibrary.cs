using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Y51_SE2Online.Core;

/// <summary>The pinned Discord Social SDK build. The client ZIP ships the Windows DLL; Pulsar and SE2PL builds fetch it
/// from se2.online. A file loads only when its SHA-256 matches the pin below.</summary>
public static class DiscordLibrary
{
	public const string SdkVersion = "1.11.24259";
	public const long MaxBytes = 40L * 1024 * 1024;
	public const string WindowsSha256 = "0688b44b738148cb0df9beca00a64f2b8b351f87a7af39035bc378008df34f0d";
	public const string LinuxSha256 = "35f1346b5046b214e75aa1fb448d67c9004f8c79b678555bf4dcf5ac0b3c4362";

	public static string FileName => OperatingSystem.IsWindows() ? "discord_partner_sdk.dll" : "libdiscord_partner_sdk.so";
	public static string Sha256 => OperatingSystem.IsWindows() ? WindowsSha256 : LinuxSha256;
	public static string Url => "https://se2.online/updates/discord_partner_sdk-" + SdkVersion + (OperatingSystem.IsWindows() ? "-win-x64.dll" : "-linux-x64.so");

	/// <summary>Krisp noise suppression (Windows only): fetched beside the SDK only when the player turns it on.</summary>
	public static readonly (string File, string Sha256)[] Krisp =
	[
		("discord_krisp.dll", "edcac3de31ba90c7569b7a1c1395f1ac7895f0739d58ab041032a9b24419c351"),
		("krisp-bvc-o-pro-v3.kef", "3f65d975ee4487931aff462e71e740a37b581817f9bad860590b194409688859"),
		("krisp-nc-o-lite-v1.kef", "7fdff67057090f402fb7688b29bf0afbd65cb1ed6a6956d2e304b5f3d84afa48"),
		("krisp-nc-o-med-v7.kef", "1b421bd27f892c6aef041496c939da4f31360fda36d55b83e48435cae89d246f"),
		("krisp-nc-o-nb-v2.kef", "b3d2737fae2e6f900f7efb33aa17a3b6e6548e48ebcfbf5bd2f0746eec04c086"),
		("krisp-vad-o-v2.kef", "092c397f12443e5f2bdd07428b9e193ce359f6a08bfb403807c540f18647b3f3"),
	];

	public static string KrispUrl(string file) => "https://se2.online/updates/discord-krisp-" + SdkVersion + "/" + file;

	public static bool Matches(Stream stream, string sha256) => Convert.ToHexStringLower(SHA256.HashData(stream)) == sha256;

	/// <summary>Discord Inc. Authenticode-signs the Social SDK's Windows DLLs (discord_partner_sdk.dll, discord_krisp.dll).
	/// With the pinned hash this ties the loaded bytes to Discord's own release, and anyone holding the file can check the
	/// signature themselves. Windows verifies the whole signature and chain offline; under Wine/Proton, whose trust store
	/// is unreliable, only the signer is checked. The Linux library carries no publisher signature.</summary>
	public static bool DiscordSigned(string path)
	{
		if (!OperatingSystem.IsWindows()) return false;
		try
		{
			string subject = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(path).Subject;
			if (!subject.StartsWith("CN=Discord Inc.,", StringComparison.Ordinal)) return false;
		}
		catch (CryptographicException) { return false; }
		return Wine() || WinTrust.Verify(path);
	}

	private static bool Wine() => System.Runtime.InteropServices.NativeLibrary.TryLoad("ntdll.dll", out IntPtr ntdll)
		&& System.Runtime.InteropServices.NativeLibrary.TryGetExport(ntdll, "wine_get_version", out _);

	private static class WinTrust
	{
		[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
		private struct FileInfo { public int Size; public string Path; public IntPtr File; public IntPtr Subject; }

		[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
		private struct Data
		{
			public int Size; public IntPtr Policy; public IntPtr SipData; public int UiChoice; public int Revocation; public int UnionChoice;
			public IntPtr File; public int StateAction; public IntPtr State; public IntPtr UrlReference; public int ProvFlags; public int UiContext; public IntPtr Signature;
		}

		[System.Runtime.InteropServices.DllImport("wintrust.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
		private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref Data data);

		public static bool Verify(string path)
		{
			var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
			var file = new FileInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<FileInfo>(), Path = path };
			IntPtr filePtr = System.Runtime.InteropServices.Marshal.AllocHGlobal(file.Size);
			try
			{
				System.Runtime.InteropServices.Marshal.StructureToPtr(file, filePtr, false);
				// No UI, no revocation lookup and cached URLs only, so the check never goes online.
				var data = new Data { Size = System.Runtime.InteropServices.Marshal.SizeOf<Data>(), UiChoice = 2, UnionChoice = 1, File = filePtr, ProvFlags = 0x10 | 0x1000 };
				return WinVerifyTrust(new IntPtr(-1), ref action, ref data) == 0;
			}
			catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { return false; }
			finally
			{
				System.Runtime.InteropServices.Marshal.DestroyStructure<FileInfo>(filePtr);
				System.Runtime.InteropServices.Marshal.FreeHGlobal(filePtr);
			}
		}
	}

	/// <summary>Downloads to a temporary name and moves it to <paramref name="path"/> only after the size cap and hash pass.
	/// Returns null on success, else why it failed.</summary>
	public static async Task<string> FetchAsync(string url, string sha256, string path, string userAgent, HttpMessageHandler handler = null)
	{
		string temp = path + ".download";
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			using var http = handler == null ? new HttpClient() : new HttpClient(handler, false);
			http.Timeout = TimeSpan.FromMinutes(2);
			http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
			using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode) return $"se2.online answered {(int)response.StatusCode}";
			if (response.Content.Headers.ContentLength > MaxBytes) return "the download is larger than 40 MB";
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			await using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
			await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
			{
				var buffer = new byte[81920];
				long total = 0;
				int count;
				while ((count = await input.ReadAsync(buffer).ConfigureAwait(false)) > 0)
				{
					if ((total += count) > MaxBytes) return "the download is larger than 40 MB";
					hash.AppendData(buffer, 0, count);
					await output.WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
				}
			}
			if (Convert.ToHexStringLower(hash.GetHashAndReset()) != sha256) return "the download failed its SHA-256 check";
			File.Move(temp, path, true);
			return null;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
		{
			return ex.Message;
		}
		finally
		{
			try { File.Delete(temp); } catch (Exception) { }
		}
	}
}
