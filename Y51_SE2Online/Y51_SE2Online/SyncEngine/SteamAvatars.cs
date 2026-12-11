using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Steamworks;

namespace Y51_SE2Online.SyncEngine;

/// <summary>Steam profile pictures (64 px) as Avalonia bitmaps, cached per account; UI thread.</summary>
internal static class SteamAvatars
{
	private static readonly Dictionary<ulong, Bitmap?> Cache = new();
	private static readonly HashSet<ulong> Requested = new();

	/// <summary>The account's picture, or null while Steam is still fetching it (ask again later).</summary>
	public static Bitmap? Get(ulong steamId)
	{
		if (steamId == 0 || !MpPlugin.SteamAvailable) return null;
		if (Cache.TryGetValue(steamId, out var cached)) return cached;
		try
		{
			var id = new CSteamID(steamId);
			// Strangers' pictures arrive only after Steam has their user information.
			if (Requested.Add(steamId)) SteamFriends.RequestUserInformation(id, false);
			int image = SteamFriends.GetMediumFriendAvatar(id);
			if (image <= 0 || !SteamUtils.GetImageSize(image, out uint width, out uint height) || width == 0) return null;
			var rgba = new byte[width * height * 4];
			if (!SteamUtils.GetImageRGBA(image, rgba, rgba.Length)) return null;
			var bitmap = new WriteableBitmap(new PixelSize((int)width, (int)height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
			using (var buffer = bitmap.Lock())
				for (int row = 0; row < height; row++)
					Marshal.Copy(rgba, row * (int)width * 4, buffer.Address + row * buffer.RowBytes, (int)width * 4);
			return Cache[steamId] = bitmap;
		}
		catch (InvalidOperationException) { return Cache[steamId] = null; }
	}
}
