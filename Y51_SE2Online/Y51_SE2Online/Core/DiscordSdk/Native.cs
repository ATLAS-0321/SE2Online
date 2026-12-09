using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Y51_SE2Online.Core.DiscordSdk;

/// <summary>Loads the pinned Discord Social SDK library (see <see cref="DiscordLibrary"/>).</summary>
internal static class NativeLoader
{
	private static IntPtr _handle;
	private static Task<bool> _loading;

	// The resolver returns this handle only; no P/Invoke in Native runs before Loaded, so the default probing never picks up an unverified copy.
	public static bool Loaded => _handle != IntPtr.Zero;

	/// <summary>Finds a verified library beside the plugin DLL or in the data folder, else downloads it once. Off the game thread.</summary>
	public static Task<bool> LoadAsync() => _loading ??= Task.Run(async () =>
	{
#if PULSAR
		// Hub builds load only a library whose publisher can be checked; the Linux build has no signature.
		if (!OperatingSystem.IsWindows()) return false;
#endif
		string file = DiscordLibrary.FileName;
		string beside = PluginPaths.DllDir == null ? null : Path.Combine(PluginPaths.DllDir, file);
		string cached = Path.Combine(PluginPaths.DataDir, "native", file);
		if (TryLoad(beside) || TryLoad(cached)) return true;
		string error = await DiscordLibrary.FetchAsync(DiscordLibrary.Url, DiscordLibrary.Sha256, cached, CommunityClient.UserAgent(MpPlugin.Version)).ConfigureAwait(false);
		if (error == null && TryLoad(cached)) return true;
		GameLog.Instance.Warn("discord: the Social SDK is not available, Discord features are off: " + (error ?? "the downloaded file did not load"));
		return false;
	});

	public static string Dir { get; private set; }

	/// <summary>Fetches the pinned Krisp files beside the loaded SDK, which loads them from there. Off the game thread.</summary>
	public static async Task<bool> KrispAsync()
	{
		if (!OperatingSystem.IsWindows() || Dir == null) return false;
		foreach (var (file, sha) in DiscordLibrary.Krisp)
		{
			string path = Path.Combine(Dir, file);
			try
			{
				if (File.Exists(path)) { using var stream = File.OpenRead(path); if (DiscordLibrary.Matches(stream, sha)) continue; }
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
			string error = await DiscordLibrary.FetchAsync(DiscordLibrary.KrispUrl(file), sha, path, CommunityClient.UserAgent(MpPlugin.Version)).ConfigureAwait(false);
			if (error != null) { GameLog.Instance.Warn("discord: noise suppression is off: " + file + ": " + error); return false; }
		}
		// The SDK loads discord_krisp.dll itself, so its publisher is checked here; the model files are data, pinned by hash.
		if (!DiscordLibrary.DiscordSigned(Path.Combine(Dir, DiscordLibrary.Krisp[0].File))) { GameLog.Instance.Warn("discord: noise suppression is off: discord_krisp.dll is not signed by Discord Inc."); return false; }
		return true;
	}

	private static bool TryLoad(string path)
	{
		if (path == null || !File.Exists(path)) return false;
		try
		{
			// Held open without write sharing while hashing and loading, so the file cannot be swapped in between.
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
			if (!DiscordLibrary.Matches(stream, DiscordLibrary.Sha256))
			{
				GameLog.Instance.Warn("discord: ignored " + path + ": its SHA-256 does not match the pinned SDK build");
				return false;
			}
			if (OperatingSystem.IsWindows() && !DiscordLibrary.DiscordSigned(path))
			{
				GameLog.Instance.Warn("discord: ignored " + path + ": it is not signed by Discord Inc.");
				return false;
			}
			IntPtr handle = NativeLibrary.Load(path);
			NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (name, _, _) => name == Native.Lib ? _handle : IntPtr.Zero);
			_handle = handle;
			Dir = Path.GetDirectoryName(path);
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or BadImageFormatException)
		{
			GameLog.Instance.Warn("discord: could not load " + path + ": " + ex.Message);
			return false;
		}
	}
}

/// <summary>The part of the Discord Social SDK C API (cdiscord.h, 1.11) the plugin uses. Every SDK object is a struct
/// holding one opaque pointer, so they are passed as pointers to an <see cref="IntPtr"/>.</summary>
internal static unsafe class Native
{
	public const string Lib = "discord_partner_sdk";
	public const ulong ApplicationId = 1559365509265231943;

	[StructLayout(LayoutKind.Sequential)]
	public struct DString { public byte* Ptr; public nuint Size; }

	/// <summary>A UTF-8 copy the SDK borrows for the length of one call.</summary>
	public sealed class Utf8 : IDisposable
	{
		private readonly IntPtr _ptr;
		public readonly DString Value;
		public Utf8(string text)
		{
			byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
			_ptr = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
			Marshal.Copy(bytes, 0, _ptr, bytes.Length);
			Value = new DString { Ptr = (byte*)_ptr, Size = (nuint)bytes.Length };
		}
		public void Dispose() => Marshal.FreeHGlobal(_ptr);
	}

	/// <summary>Reads a string the SDK handed over and frees it.</summary>
	public static string Take(DString s)
	{
		if (s.Ptr == null) return "";
		string text = Encoding.UTF8.GetString(s.Ptr, (int)s.Size);
		Discord_Free(s.Ptr);
		return text;
	}

	public const int StatusReady = 3;
	public const int TokenBearer = 1;
	public const int ExternalDiscordBotIssuedAccessToken = 5;
	public const int ActivityPlaying = 0;
	public const int PartyPublic = 1;

	[DllImport(Lib)] public static extern void Discord_Free(void* ptr);
	[DllImport(Lib)] public static extern void Discord_RunCallbacks();

	[DllImport(Lib)] public static extern void Discord_Client_Init(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Client_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Client_SetApplicationId(IntPtr* self, ulong applicationId);
	[DllImport(Lib)] public static extern void Discord_Client_Connect(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Client_Disconnect(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Client_GetDefaultPresenceScopes(DString* returnValue);
	[DllImport(Lib)] public static extern void Discord_Client_SetStatusChangedCallback(IntPtr* self, delegate* unmanaged[Cdecl]<int, int, int, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_UpdateToken(IntPtr* self, int tokenType, DString token, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_RefreshToken(IntPtr* self, ulong applicationId, DString refreshToken, delegate* unmanaged[Cdecl]<IntPtr*, DString, DString, int, int, DString, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_Authorize(IntPtr* self, IntPtr* args, delegate* unmanaged[Cdecl]<IntPtr*, DString, DString, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_CreateAuthorizationCodeVerifier(IntPtr* self, IntPtr* returnValue);
	[DllImport(Lib)] public static extern void Discord_Client_GetToken(IntPtr* self, ulong applicationId, DString code, DString codeVerifier, DString redirectUri, delegate* unmanaged[Cdecl]<IntPtr*, DString, DString, int, int, DString, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_GetTokenFromProvisionalMerge(IntPtr* self, ulong applicationId, DString code, DString codeVerifier, DString redirectUri, int externalAuthType, DString externalAuthToken, delegate* unmanaged[Cdecl]<IntPtr*, DString, DString, int, int, DString, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_UpdateRichPresence(IntPtr* self, IntPtr* activity, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);

	[DllImport(Lib)] public static extern void Discord_ClientResult_Drop(IntPtr* self);
	[DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_ClientResult_Successful(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_ClientResult_Error(IntPtr* self, DString* returnValue);

	[DllImport(Lib)] public static extern void Discord_AuthorizationCodeVerifier_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_AuthorizationCodeVerifier_Challenge(IntPtr* self, IntPtr* returnValue);
	[DllImport(Lib)] public static extern void Discord_AuthorizationCodeVerifier_Verifier(IntPtr* self, DString* returnValue);
	[DllImport(Lib)] public static extern void Discord_AuthorizationCodeChallenge_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_AuthorizationArgs_Init(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_AuthorizationArgs_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_AuthorizationArgs_SetClientId(IntPtr* self, ulong value);
	[DllImport(Lib)] public static extern void Discord_AuthorizationArgs_SetScopes(IntPtr* self, DString value);
	[DllImport(Lib)] public static extern void Discord_AuthorizationArgs_SetCodeChallenge(IntPtr* self, IntPtr* value);

	[DllImport(Lib)] public static extern void Discord_Activity_Init(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Activity_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Activity_SetType(IntPtr* self, int value);
	[DllImport(Lib)] public static extern void Discord_Activity_SetDetails(IntPtr* self, DString* value);
	[DllImport(Lib)] public static extern void Discord_Activity_SetState(IntPtr* self, DString* value);
	[DllImport(Lib)] public static extern void Discord_Activity_SetParty(IntPtr* self, IntPtr* value);
	[DllImport(Lib)] public static extern void Discord_Activity_SetSecrets(IntPtr* self, IntPtr* value);
	[DllImport(Lib)] public static extern void Discord_Activity_SetTimestamps(IntPtr* self, IntPtr* value);
	[DllImport(Lib)] public static extern void Discord_ActivityParty_Init(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_ActivityParty_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_ActivityParty_SetId(IntPtr* self, DString value);
	[DllImport(Lib)] public static extern void Discord_ActivityParty_SetCurrentSize(IntPtr* self, int value);
	[DllImport(Lib)] public static extern void Discord_ActivityParty_SetMaxSize(IntPtr* self, int value);
	[DllImport(Lib)] public static extern void Discord_ActivityParty_SetPrivacy(IntPtr* self, int value);
	[DllImport(Lib)] public static extern void Discord_ActivitySecrets_Init(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_ActivitySecrets_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_ActivitySecrets_SetJoin(IntPtr* self, DString value);
	[DllImport(Lib)] public static extern void Discord_ActivityTimestamps_Init(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_ActivityTimestamps_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_ActivityTimestamps_SetStart(IntPtr* self, ulong value);
	[DllImport(Lib)] public static extern void Discord_Activity_SetSupportedPlatforms(IntPtr* self, int value);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Activity_ApplicationId(IntPtr* self, ulong* returnValue);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Activity_Details(IntPtr* self, DString* returnValue);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Activity_State(IntPtr* self, DString* returnValue);
	[DllImport(Lib)] public static extern void Discord_Activity_Name(IntPtr* self, DString* returnValue);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Activity_Party(IntPtr* self, IntPtr* returnValue);
	[DllImport(Lib)] public static extern void Discord_ActivityParty_Id(IntPtr* self, DString* returnValue);
	[DllImport(Lib)] public static extern int Discord_ActivityParty_CurrentSize(IntPtr* self);
	[DllImport(Lib)] public static extern int Discord_ActivityParty_MaxSize(IntPtr* self);

	public const int PlatformDesktop = 1;
	public const int RelationNone = 0, RelationFriend = 1, RelationBlocked = 2, RelationIncoming = 3, RelationOutgoing = 4;
	public const int StatusOnline = 0, StatusOffline = 1, StatusIdle = 3, StatusDnd = 4, StatusInvisible = 5, StatusStreaming = 6;
	public const int InviteJoin = 1;
	public const int AudioVad = 1, AudioPtt = 2;

	/// <summary>A span of one-pointer handles (relationships, messages, guild channels).</summary>
	[StructLayout(LayoutKind.Sequential)] public struct Span { public IntPtr* Ptr; public nuint Size; }
	[StructLayout(LayoutKind.Sequential)] public struct U64Span { public ulong* Ptr; public nuint Size; }
	[StructLayout(LayoutKind.Sequential)] public struct Properties { public nuint Size; public DString* Keys; public DString* Values; }
	/// <summary>Discord_Call is the one SDK object three pointers wide.</summary>
	[StructLayout(LayoutKind.Sequential)] public struct Call { public IntPtr A, B, C; }

	[DllImport(Lib)] public static extern void Discord_FreeProperties(Properties props);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Client_RegisterLaunchSteamApplication(IntPtr* self, ulong applicationId, uint steamAppId);
	[DllImport(Lib)] public static extern void Discord_Client_SetActivityJoinCallback(IntPtr* self, delegate* unmanaged[Cdecl]<DString, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SetActivityInviteCreatedCallback(IntPtr* self, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SetRelationshipCreatedCallback(IntPtr* self, delegate* unmanaged[Cdecl]<ulong, byte, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SetRelationshipDeletedCallback(IntPtr* self, delegate* unmanaged[Cdecl]<ulong, byte, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SetUserUpdatedCallback(IntPtr* self, delegate* unmanaged[Cdecl]<ulong, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_GetRelationships(IntPtr* self, Span* returnValue);
	[DllImport(Lib)] public static extern int Discord_RelationshipHandle_DiscordRelationshipType(IntPtr* self);
	[DllImport(Lib)] public static extern int Discord_RelationshipHandle_GameRelationshipType(IntPtr* self);
	[DllImport(Lib)] public static extern ulong Discord_RelationshipHandle_Id(IntPtr* self);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_RelationshipHandle_User(IntPtr* self, IntPtr* returnValue);
	[DllImport(Lib)] public static extern void Discord_RelationshipHandle_Drop(IntPtr* self);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Client_GetUser(IntPtr* self, ulong userId, IntPtr* returnValue);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Client_GetCurrentUserV2(IntPtr* self, IntPtr* returnValue);
	[DllImport(Lib)] public static extern void Discord_UserHandle_DisplayName(IntPtr* self, DString* returnValue);
	[DllImport(Lib)] public static extern void Discord_UserHandle_Username(IntPtr* self, DString* returnValue);
	[DllImport(Lib)] public static extern int Discord_UserHandle_Status(IntPtr* self);
	[DllImport(Lib)] public static extern ulong Discord_UserHandle_Id(IntPtr* self);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_UserHandle_GameActivity(IntPtr* self, IntPtr* returnValue);
	[DllImport(Lib)] public static extern void Discord_UserHandle_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern ulong Discord_ActivityInvite_SenderId(IntPtr* self);
	[DllImport(Lib)] public static extern int Discord_ActivityInvite_Type(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_ActivityInvite_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Client_AcceptActivityInvite(IntPtr* self, IntPtr* invite, delegate* unmanaged[Cdecl]<IntPtr*, DString, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SendActivityInvite(IntPtr* self, ulong userId, DString content, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SendDiscordFriendRequest(IntPtr* self, DString username, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_AcceptDiscordFriendRequest(IntPtr* self, ulong userId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_RejectDiscordFriendRequest(IntPtr* self, ulong userId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_CancelDiscordFriendRequest(IntPtr* self, ulong userId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_AcceptGameFriendRequest(IntPtr* self, ulong userId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_RejectGameFriendRequest(IntPtr* self, ulong userId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_RemoveDiscordAndGameFriend(IntPtr* self, ulong userId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_BlockUser(IntPtr* self, ulong userId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_UnblockUser(IntPtr* self, ulong userId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern int Discord_ClientResult_Status(IntPtr* self);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_ClientResult_Retryable(IntPtr* self);
	[DllImport(Lib)] public static extern float Discord_ClientResult_RetryAfter(IntPtr* self);

	[DllImport(Lib)] public static extern void Discord_Client_GetDefaultCommunicationScopes(DString* returnValue);
	[DllImport(Lib)] public static extern void Discord_Client_CreateOrJoinLobbyWithMetadata(IntPtr* self, DString secret, Properties lobbyMetadata, Properties memberMetadata, delegate* unmanaged[Cdecl]<IntPtr*, ulong, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_LeaveLobby(IntPtr* self, ulong lobbyId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Client_GetLobbyHandle(IntPtr* self, ulong lobbyId, IntPtr* returnValue);
	[DllImport(Lib)] public static extern void Discord_LobbyHandle_LobbyMemberIds(IntPtr* self, U64Span* returnValue);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_LobbyHandle_GetLobbyMemberHandle(IntPtr* self, ulong memberId, IntPtr* returnValue);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_LobbyHandle_LinkedChannel(IntPtr* self, IntPtr* returnValue);
	[DllImport(Lib)] public static extern void Discord_LobbyHandle_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_LinkedChannel_Name(IntPtr* self, DString* returnValue);
	[DllImport(Lib)] public static extern void Discord_LinkedChannel_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_LobbyMemberHandle_Metadata(IntPtr* self, Properties* returnValue);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_LobbyMemberHandle_User(IntPtr* self, IntPtr* returnValue);
	[DllImport(Lib)] public static extern void Discord_LobbyMemberHandle_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Client_SetLobbyMemberAddedCallback(IntPtr* self, delegate* unmanaged[Cdecl]<ulong, ulong, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SetLobbyMemberRemovedCallback(IntPtr* self, delegate* unmanaged[Cdecl]<ulong, ulong, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SendLobbyMessage(IntPtr* self, ulong lobbyId, DString content, delegate* unmanaged[Cdecl]<IntPtr*, ulong, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SendUserMessage(IntPtr* self, ulong recipientId, DString content, delegate* unmanaged[Cdecl]<IntPtr*, ulong, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_GetLobbyMessagesWithLimit(IntPtr* self, ulong lobbyId, int limit, delegate* unmanaged[Cdecl]<IntPtr*, Span, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_GetUserMessagesWithLimit(IntPtr* self, ulong recipientId, int limit, delegate* unmanaged[Cdecl]<IntPtr*, Span, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SetMessageCreatedCallback(IntPtr* self, delegate* unmanaged[Cdecl]<ulong, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SetMessageUpdatedCallback(IntPtr* self, delegate* unmanaged[Cdecl]<ulong, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Client_GetMessageHandle(IntPtr* self, ulong messageId, IntPtr* returnValue);
	[DllImport(Lib)] public static extern ulong Discord_MessageHandle_Id(IntPtr* self);
	[DllImport(Lib)] public static extern ulong Discord_MessageHandle_AuthorId(IntPtr* self);
	[DllImport(Lib)] public static extern ulong Discord_MessageHandle_ChannelId(IntPtr* self);
	[DllImport(Lib)] public static extern ulong Discord_MessageHandle_RecipientId(IntPtr* self);
	[DllImport(Lib)] public static extern ulong Discord_MessageHandle_SentTimestamp(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_MessageHandle_Content(IntPtr* self, DString* returnValue);
	[DllImport(Lib)] public static extern void Discord_MessageHandle_ModerationMetadata(IntPtr* self, Properties* returnValue);
	[DllImport(Lib)] public static extern void Discord_MessageHandle_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Client_GetGuildChannels(IntPtr* self, ulong guildId, delegate* unmanaged[Cdecl]<IntPtr*, Span, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_GuildChannel_Name(IntPtr* self, DString* returnValue);
	[DllImport(Lib)] public static extern ulong Discord_GuildChannel_Id(IntPtr* self);
	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_GuildChannel_IsLinkable(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_GuildChannel_Drop(IntPtr* self);
	[DllImport(Lib)] public static extern void Discord_Client_LinkChannelToLobby(IntPtr* self, ulong lobbyId, ulong channelId, delegate* unmanaged[Cdecl]<IntPtr*, IntPtr, void> cb, IntPtr free, IntPtr userData);

	[DllImport(Lib)][return: MarshalAs(UnmanagedType.U1)] public static extern bool Discord_Client_StartCall(IntPtr* self, ulong channelId, Call* returnValue);
	[DllImport(Lib)] public static extern void Discord_Client_EndCall(IntPtr* self, ulong channelId, delegate* unmanaged[Cdecl]<IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Client_SetSelfMuteAll(IntPtr* self, [MarshalAs(UnmanagedType.U1)] bool mute);
	[DllImport(Lib)] public static extern void Discord_Client_SetSelfDeafAll(IntPtr* self, [MarshalAs(UnmanagedType.U1)] bool deaf);
	[DllImport(Lib)] public static extern void Discord_Client_SetNoiseCancellation(IntPtr* self, [MarshalAs(UnmanagedType.U1)] bool on);
	[DllImport(Lib)] public static extern void Discord_Call_SetAudioMode(Call* self, int audioMode);
	[DllImport(Lib)] public static extern void Discord_Call_SetPTTActive(Call* self, [MarshalAs(UnmanagedType.U1)] bool active);
	[DllImport(Lib)] public static extern void Discord_Call_SetParticipantVolume(Call* self, ulong userId, float volume);
	[DllImport(Lib)] public static extern void Discord_Call_SetSpeakingStatusChangedCallback(Call* self, delegate* unmanaged[Cdecl]<ulong, byte, IntPtr, void> cb, IntPtr free, IntPtr userData);
	[DllImport(Lib)] public static extern void Discord_Call_Drop(Call* self);

	/// <summary>Reads a callback's result and frees it: null on success, else player-facing text (rate limits name the wait).</summary>
	public static string TakeFailure(IntPtr* result, string what)
	{
		if (Discord_ClientResult_Successful(result)) { Discord_ClientResult_Drop(result); return null; }
		int status = Discord_ClientResult_Status(result);
		bool retryable = Discord_ClientResult_Retryable(result);
		float after = Discord_ClientResult_RetryAfter(result);
		return DiscordJoins.Failure(what, status, retryable, after, TakeError(result));
	}

	/// <summary>Reads one value of a properties map the SDK handed over, then frees the map.</summary>
	public static string TakeProperty(Properties props, string key)
	{
		string value = null;
		for (nuint i = 0; i < props.Size; i++)
			if (Read(props.Keys[i]) == key) { value = Read(props.Values[i]); break; }
		Discord_FreeProperties(props);
		return value;
	}

	public static string Read(DString s) => s.Ptr == null ? "" : Encoding.UTF8.GetString(s.Ptr, (int)s.Size);

	/// <summary>Reads a callback's result (success or its error text) and frees it.</summary>
	public static string TakeError(IntPtr* result)
	{
		string error = null;
		if (!Discord_ClientResult_Successful(result))
		{
			DString text;
			Discord_ClientResult_Error(result, &text);
			error = Take(text);
			if (error.Length == 0) error = "unknown error";
		}
		Discord_ClientResult_Drop(result);
		return error;
	}
}
