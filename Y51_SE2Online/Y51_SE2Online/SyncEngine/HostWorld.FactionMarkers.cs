using System;
using System.Collections.Generic;
using System.Linq;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.DCS.Components;
using Y51_SE2Online.Core;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;

namespace Y51_SE2Online.SyncEngine;

// Each online faction member is a live GPS marker in the other members' GPS lists, so they show on the map and the HUD.
// The markers carry an identifier, so ones left in a save (server stopped, player offline) go at that player's next pass.
internal sealed partial class HostWorld
{
	private const string FactionMarkerPrefix = "se2online-faction:";
	private const int FactionMarkersIntervalMs = 2000;
	private static readonly bool FactionMarkersOff = MpPlugin.LaunchArgs.Contains(Core.MpOptions.Prefix + "factionmarkers:off");

	private long _nextFactionMarkersMs;
	private readonly HashSet<long> _factionMarkerViewers = new();

	private void UpdateFactionMarkers(Session session, long now)
	{
		if (FactionMarkersOff || now < _nextFactionMarkersMs || _host is not { } host) return;
		_nextFactionMarkersMs = now + FactionMarkersIntervalMs;
		try
		{
			var online = new Dictionary<long, (string Name, Vector3D At)>();
			foreach (var p in host.PlayerTable())
				if (p.Connected && p.Identity != 0 && _allJoiners.FirstOrDefault(j => j.ClientId == p.ClientId).Character is { } character
					&& character.TryGet<CharacterLifeComponent>()?.IsAlive == true)
					online[p.Identity] = (p.Name, At(character));
			var config = Singleton<DefinitionManager>.Instance.GetConfiguration<GPSMarkersConfiguration>();
			var perPlayer = session.Get<IPerPlayerData>();
			foreach (long viewer in online.Keys.Union(_factionMarkerViewers).ToList())
			{
				var markers = perPlayer.GetPerPlayerData<GPSMarkersServerData>(new IdentityId(viewer)).GPSMarkers;
				var mates = online.ContainsKey(viewer) ? TeamPermissions.OnlineFactionOf(viewer)?.Members.Where(m => m != viewer && online.ContainsKey(m)).ToHashSet() : null;
				foreach (var marker in markers.ToArray())
					if (marker.Identifier is { } id && id.StartsWith(FactionMarkerPrefix, StringComparison.Ordinal)
						&& !(long.TryParse(id.AsSpan(FactionMarkerPrefix.Length), out long member) && mates?.Contains(member) == true))
						markers.Remove(marker);
				if (mates is not { Count: > 0 })
				{
					_factionMarkerViewers.Remove(viewer);
					continue;
				}
				_factionMarkerViewers.Add(viewer);
				foreach (long member in mates)
				{
					var (name, at) = online[member];
					string id = FactionMarkerPrefix + member;
					var marker = markers.FirstOrDefault(m => m.Identifier == id);
					if (marker == null)
						markers.Add(new GPSMarker(config.PlayerMadeMarkerType, name, "Faction member (SE2 Online)", at, config.PlayerCreatedMarkerIcon,
							new ColorSRGB((byte)80, (byte)200, (byte)255, (byte)255), alwaysShow: true, hidden: false, identifier: id));
					else
					{
						if (marker.Name != name) marker.Name = name;
						if (Vector3D.DistanceSquared(marker.Position, at) > 25) marker.Position = at;
					}
				}
			}
		}
		catch (Exception ex) { _log.WarnOnce("faction-markers", "faction markers: " + ex.Message); }
	}
}
