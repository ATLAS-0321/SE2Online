using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Y51_SE2Online.Core;
using Y51_SE2Online.Core.DiscordSdk;
using Y51_SE2Online.NetHost;

namespace Y51_SE2Online.SyncEngine;

/// <summary>Discord Social SDK client: signs in with a provisional account from se2.online (or the linked account's
/// refresh token), offers Link Discord and keeps Rich Presence current. Runs on the game thread; the SDK calls back
/// from <see cref="Native.Discord_RunCallbacks"/> on the same thread.</summary>
internal static unsafe partial class DiscordPresence
{
	private static IntPtr* _client;
	private static Task<CommunityDiscordToken> _signIn;
	private static string _refresh, _provisional, _verifier, _shown, _shownDetails;
	private static bool _ready, _failed, _restart;
	private static long _checkedAt, _since;
	private static Action<string> _linkDone;
	private static volatile Action<string> _linkRequest;

	private static bool Off => MpPlugin.LaunchArgs.Any(a => a.Equals(MpOptions.Prefix + "discord:off", StringComparison.OrdinalIgnoreCase));
	public static bool Running => _client != null;

	private static bool _broken;

	public static void Tick()
	{
		if (_broken) return;
		try { Step(); }
		catch (Exception ex) { _broken = true; GameLog.Instance.Warn("discord: turned off for this game run: " + ex); }
	}

	private static void Step()
	{
		bool wanted = !Dedicated.DedicatedRuntime.Requested && MpMenu.Settings.DiscordPresence && !Off && CommunityPage.Client.Token != null;
		if (!wanted || _restart)
		{
			if (_client != null || _signIn != null || _restart) Stop();
			return;
		}
		if (_failed) return;
		if (_client == null) { Start(); return; }
		Native.Discord_RunCallbacks();
		if (_linkRequest is { } done) { _linkRequest = null; Authorize(done); }
		if (_ready) Present();
		SocialStep();
	}

	/// <summary>Link Discord from the Community tab; <paramref name="done"/> gets the outcome, on any thread.</summary>
	public static void Link(Action<string> done)
	{
		if (!Running) done("Discord is off. Turn on \"Show what I'm playing on Discord\" in settings.");
		else _linkRequest = done;
	}

	public static void Stop()
	{
		if (_client != null)
		{
			StopSocial();
			Native.Discord_Client_Drop(_client);
			Marshal.FreeHGlobal((IntPtr)_client);
			_client = null;
		}
		_signIn = null;
		_refresh = _provisional = _verifier = _shown = null;
		_ready = _failed = _restart = false;
		_linkRequest = null;
		Finish("Discord is off.");
	}

	private static void Start()
	{
		Task<bool> library = NativeLoader.LoadAsync();
		if (!library.IsCompleted) return;
		if (!library.IsCompletedSuccessfully || !library.Result) { _failed = true; return; }
		if (_signIn == null)
		{
			_refresh = DiscordToken.Load();
			CommunityClient community = CommunityPage.Client;
			_signIn = _refresh != null ? Task.FromResult<CommunityDiscordToken>(null) : Task.Run(() => community.DiscordTokenAsync());
		}
		if (!_signIn.IsCompleted) return;
		Task<CommunityDiscordToken> signIn = _signIn;
		if (_refresh == null && !signIn.IsCompletedSuccessfully)
		{
			GameLog.Instance.Warn("discord: sign-in failed, Discord is off for now: " + signIn.Exception?.GetBaseException().Message);
			_failed = true;
			return;
		}
		_client = (IntPtr*)Marshal.AllocHGlobal(IntPtr.Size);
		Native.Discord_Client_Init(_client);
		Native.Discord_Client_SetApplicationId(_client, Native.ApplicationId);
		Native.Discord_Client_SetStatusChangedCallback(_client, &OnStatus, IntPtr.Zero, IntPtr.Zero);
		AttachSocial();
		if (_refresh != null)
		{
			using var refresh = new Native.Utf8(_refresh);
			Native.Discord_Client_RefreshToken(_client, Native.ApplicationId, refresh.Value, &OnRefreshed, IntPtr.Zero, IntPtr.Zero);
		}
		else if (signIn.Result.Linked) GameLog.Instance.Info("discord: this Steam account is linked to Discord; press Link Discord on the Community tab to sign in on this PC");
		else Connect(_provisional = signIn.Result.AccessToken);
	}

	private static void Connect(string accessToken)
	{
		using var token = new Native.Utf8(accessToken);
		Native.Discord_Client_UpdateToken(_client, Native.TokenBearer, token.Value, &OnTokenUpdated, IntPtr.Zero, IntPtr.Zero);
	}

	private static void Authorize(Action<string> done)
	{
		Finish(null);
		_linkDone = done;
		IntPtr verifier, challenge, args;
		Native.DString verifierText, scopes;
		Native.Discord_Client_CreateAuthorizationCodeVerifier(_client, &verifier);
		Native.Discord_AuthorizationCodeVerifier_Challenge(&verifier, &challenge);
		Native.Discord_AuthorizationCodeVerifier_Verifier(&verifier, &verifierText);
		_verifier = Native.Take(verifierText);
		Native.Discord_AuthorizationCodeVerifier_Drop(&verifier);
		// Lobbies, DMs and voice need the communication scopes; a link made without them is relinked to get them.
		if (MpMenu.Settings.DiscordBeta) Native.Discord_Client_GetDefaultCommunicationScopes(&scopes);
		else Native.Discord_Client_GetDefaultPresenceScopes(&scopes);
		using var scopeText = new Native.Utf8(Native.Take(scopes));
		Native.Discord_AuthorizationArgs_Init(&args);
		Native.Discord_AuthorizationArgs_SetClientId(&args, Native.ApplicationId);
		Native.Discord_AuthorizationArgs_SetScopes(&args, scopeText.Value);
		Native.Discord_AuthorizationArgs_SetCodeChallenge(&args, &challenge);
		Native.Discord_Client_Authorize(_client, &args, &OnAuthorized, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_AuthorizationArgs_Drop(&args);
		Native.Discord_AuthorizationCodeChallenge_Drop(&challenge);
	}

	private static void Finish(string text)
	{
		Action<string> done = _linkDone;
		_linkDone = null;
		if (text != null) done?.Invoke(text);
	}

	private static void Present()
	{
		long now = Environment.TickCount64;
		// Discord accepts about 5 presence updates per 20 s.
		if (now - _checkedAt < 5000) return;
		_checkedAt = now;
		var (details, state, size, max, secret) = Describe();
		string key = string.Join("|", details, state, size, max, secret);
		if (key == _shown) return;
		_shown = key;
		_secret = secret;
		if (details != _shownDetails) { _shownDetails = details; _since = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }

		IntPtr activity, timestamps;
		Native.Discord_Activity_Init(&activity);
		Native.Discord_Activity_SetType(&activity, Native.ActivityPlaying);
		Native.Discord_Activity_SetSupportedPlatforms(&activity, Native.PlatformDesktop);
		using var detailsText = new Native.Utf8(details);
		Native.DString detailsValue = detailsText.Value;
		Native.Discord_Activity_SetDetails(&activity, &detailsValue);
		using var stateText = new Native.Utf8(state);
		Native.DString stateValue = stateText.Value;
		if (state != null) Native.Discord_Activity_SetState(&activity, &stateValue);
		Native.Discord_ActivityTimestamps_Init(&timestamps);
		Native.Discord_ActivityTimestamps_SetStart(&timestamps, (ulong)_since);
		Native.Discord_Activity_SetTimestamps(&activity, &timestamps);
		Native.Discord_ActivityTimestamps_Drop(&timestamps);
		if (max > 0)
		{
			IntPtr party;
			// Friends read the party id, so a listed server's address in it gives them a direct Join button.
			using var partyId = new Native.Utf8(secret ?? details);
			Native.Discord_ActivityParty_Init(&party);
			Native.Discord_ActivityParty_SetId(&party, partyId.Value);
			Native.Discord_ActivityParty_SetCurrentSize(&party, Math.Clamp(size, 1, max));
			Native.Discord_ActivityParty_SetMaxSize(&party, max);
			if (secret != null) Native.Discord_ActivityParty_SetPrivacy(&party, Native.PartyPublic);
			Native.Discord_Activity_SetParty(&activity, &party);
			Native.Discord_ActivityParty_Drop(&party);
		}
		if (secret != null)
		{
			IntPtr secrets;
			using var join = new Native.Utf8(secret);
			Native.Discord_ActivitySecrets_Init(&secrets);
			Native.Discord_ActivitySecrets_SetJoin(&secrets, join.Value);
			Native.Discord_Activity_SetSecrets(&activity, &secrets);
			Native.Discord_ActivitySecrets_Drop(&secrets);
		}
		Native.Discord_Client_UpdateRichPresence(_client, &activity, &OnPresence, IntPtr.Zero, IntPtr.Zero);
		Native.Discord_Activity_Drop(&activity);
	}

	// Only a listed dedicated server's public address goes into the join secret; co-op hosts' addresses never do.
	private static (string Details, string State, int Size, int Max, string Secret) Describe()
	{
		MpOptions current = MpPlugin.Controller?.Current;
		DirectoryListing listing = CommunityPage.CurrentListing();
		string server = listing == null ? null : CommunityClient.Clean(listing.Name, 100);
		if (MpMenu.Busy) return (current?.Host == true ? "Starting a world" : "Joining " + (server ?? "a server"), null, 0, 0, null);
		if (current?.Host == true && MpMenu.HasWorld)
			return ("Hosting " + CommunityClient.Clean(current.SessionName, 100), "Co-op", NetSession.Current?.Host?.PlayerTable().Count(p => p.Connected) ?? 1, current.MaxPlayers, null);
		if (MpMenu.Joined)
			return listing == null ? ("Playing on a co-op world", null, 0, 0, null) : ("Playing on " + server, "Dedicated server", listing.Players, listing.MaxPlayers, DiscordJoins.Secret(listing.Address));
		return ("In the menu", null, 0, 0, null);
	}

	private static void OnLinked(string accessToken, string refreshToken)
	{
		DiscordToken.Save(refreshToken);
		_provisional = null;
		Connect(accessToken);
		Action<string> done = _linkDone;
		_linkDone = null;
		DiscordToken.Record(CommunityPage.Client, accessToken, done);
	}

	// Callbacks: an exception escaping one would end the process, so each catches everything.

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnStatus(int status, int error, int detail, IntPtr userData)
	{
		try
		{
			bool ready = status == Native.StatusReady;
			if (ready && !_ready) GameLog.Instance.Info("discord: connected");
			if (!ready) _shown = null;
			_ready = ready;
			if (error != 0) GameLog.Instance.Warn($"discord: connection error {error} ({detail})");
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnTokenUpdated(IntPtr* result, IntPtr userData)
	{
		try
		{
			string error = Native.TakeError(result);
			if (error == null) Native.Discord_Client_Connect(_client);
			else { GameLog.Instance.Warn("discord: token refused: " + error); _failed = true; }
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnRefreshed(IntPtr* result, Native.DString access, Native.DString refresh, int tokenType, int expiresIn, Native.DString scopes, IntPtr userData)
	{
		try
		{
			string accessToken = Native.Take(access), refreshToken = Native.Take(refresh);
			Native.Take(scopes);
			string error = Native.TakeError(result);
			if (error == null) { DiscordToken.Save(refreshToken); Connect(accessToken); return; }
			// A revoked link: forget it and start over with a provisional sign-in.
			GameLog.Instance.Warn("discord: the linked account's sign-in expired: " + error);
			DiscordToken.Delete();
			_restart = true;
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnAuthorized(IntPtr* result, Native.DString code, Native.DString redirectUri, IntPtr userData)
	{
		try
		{
			string codeText = Native.Take(code), redirect = Native.Take(redirectUri);
			string error = Native.TakeError(result);
			if (error != null) { Finish("Discord linking did not finish: " + error); return; }
			using var c = new Native.Utf8(codeText);
			using var v = new Native.Utf8(_verifier);
			using var r = new Native.Utf8(redirect);
			if (_provisional == null) Native.Discord_Client_GetToken(_client, Native.ApplicationId, c.Value, v.Value, r.Value, &OnToken, IntPtr.Zero, IntPtr.Zero);
			else
			{
				using var p = new Native.Utf8(_provisional);
				Native.Discord_Client_GetTokenFromProvisionalMerge(_client, Native.ApplicationId, c.Value, v.Value, r.Value, Native.ExternalDiscordBotIssuedAccessToken, p.Value, &OnToken, IntPtr.Zero, IntPtr.Zero);
			}
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnToken(IntPtr* result, Native.DString access, Native.DString refresh, int tokenType, int expiresIn, Native.DString scopes, IntPtr userData)
	{
		try
		{
			string accessToken = Native.Take(access), refreshToken = Native.Take(refresh);
			Native.Take(scopes);
			string error = Native.TakeError(result);
			if (error == null) OnLinked(accessToken, refreshToken);
			else Finish("Discord did not link the account: " + error);
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}

	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
	private static void OnPresence(IntPtr* result, IntPtr userData)
	{
		try
		{
			string error = Native.TakeError(result);
			if (error != null) GameLog.Instance.Warn("discord: Rich Presence update failed: " + error);
		}
		catch (Exception ex) { GameLog.Instance.Warn("discord: " + ex); }
	}
}

/// <summary>The linked Discord account's refresh token, DPAPI-encrypted like the community token. Sign-out deletes it.</summary>
internal static class DiscordToken
{
	private static string FilePath => PluginPaths.AccountData("Y51_SE2Online.discord.bin");

	public static string Load()
	{
		try
		{
			if (!File.Exists(FilePath)) return null;
			byte[] plain = CommunityToken.Dpapi(File.ReadAllBytes(FilePath), false);
			return plain is { Length: > 0 } ? Encoding.UTF8.GetString(plain) : null;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
	}

	public static void Save(string token)
	{
		if (string.IsNullOrEmpty(token)) return;
		try
		{
			byte[] secret = CommunityToken.Dpapi(Encoding.UTF8.GetBytes(token), true);
			if (secret != null) File.WriteAllBytes(FilePath, secret);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { GameLog.Instance.Warn("discord: link not saved: " + ex.Message); }
	}

	public static void Delete()
	{
		try { File.Delete(FilePath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
	}

	/// <summary>Tells se2.online about a finished link, off the game thread.</summary>
	public static void Record(CommunityClient community, string accessToken, Action<string> done) => Task.Run(async () =>
	{
		try { done?.Invoke("Discord linked as " + CommunityClient.Clean((await community.DiscordLinkedAsync(accessToken).ConfigureAwait(false)).Name, 80) + "."); }
		catch (CommunityException ex) { done?.Invoke("Discord is linked in the game, but se2.online did not record it: " + ex.Message); }
	});
}
