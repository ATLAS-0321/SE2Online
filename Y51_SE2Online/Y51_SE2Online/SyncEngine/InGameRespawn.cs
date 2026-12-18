using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using HarmonyLib;
using Keen.Game2.Client.UI.Death;
using Keen.Game2.Simulation.GameSystems.Respawn;
using Keen.Game2.Simulation.StreamedUI.Respawn;
using Keen.VRage.UI.AvaloniaInterface.Utilities;
using Y51_SE2Online.Core;
using Y51_SE2Online.KeenNetcode;
using Y51_SE2Online.Sync;
using C = Y51_SE2Online.SyncEngine.RespawnCardsUi;
using L = Y51_SE2Online.Sync.LoadScreenLayout;

namespace Y51_SE2Online.SyncEngine;

/// <summary>
/// SE2 Online's spawn menu inside the game's own respawn screen. <see cref="KeenRespawn"/> opens that screen
/// (InGameUI.OpenRespawnScreen, as the game does) while the host's menu waits; this adds to it: the wordmark, the home base
/// first in the game's row of points, our status, distance and planet on the game's entries, and every other card of the
/// menu as more entries. The game's toggles, Refresh and Respawn buttons stay in charge: its Home, Closest and Default
/// answers and a picked extra entry are mapped back onto the menu (<see cref="Resolve"/>). If anything here fails the
/// additions are taken out again and the plain overlay (<see cref="RespawnScreen"/>) takes over.
/// </summary>
internal static class InGameRespawn
{
    // Bisect switch: -y51online:respawnscreen:off uses the plain overlay instead of the game's screen.
    private static readonly bool Off = MpPlugin.LaunchArgs.Contains(MpOptions.Prefix + "respawnscreen:off");

    // 4.2 replaced the request-type radio with a list of options; these read and pick the option of one request type.
    private static RespawnRequestType Requested(RespawnScreenViewModel vm) => vm.SelectedOption?.Type ?? RespawnRequestType.Default;

    private static void Request(RespawnScreenViewModel vm, RespawnRequestType type)
        => vm.SelectedOption = type == RespawnRequestType.Default ? null : vm.Options.FirstOrDefault(o => o.Type == type);

    /// <summary>The overlay shows the menu instead of the game's screen: switched off or a hook did not install (for the
    /// session), or this spawn's screen failed (until the next spawn, <see cref="Begin"/>).</summary>
    internal static bool Fallback => Off || _installFailed || _screenFailed;

    private static volatile bool _installFailed, _screenFailed, _expecting, _cancelled;
    private static long _openedMs;
    private static volatile RespawnScreenViewModel _vm;
    private static volatile bool _shown;
    // The player's pick among our extra entries, kept by what it is: a new menu (home set or cleared) renumbers the cards.
    private static volatile SpawnOption _picked;
    // What ConfirmRespawn approved; the pick can still change (a double click's second release, a new menu) before Resolve.
    private static volatile SpawnOption _confirmed;

    internal static void Install(Harmony harmony)
    {
        if (Off) { GameLog.Instance.Info("spawn: the game's respawn screen is off (launch option); the plain spawn list shows the menu"); return; }
        try
        {
            harmony.Patch(AccessTools.GetDeclaredConstructors(typeof(RespawnScreenViewModel)).Single(), postfix: new HarmonyMethod(typeof(InGameRespawn), nameof(ModelPostfix)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(RespawnScreenViewModel), nameof(RespawnScreenViewModel.HasValidSelection)), postfix: new HarmonyMethod(typeof(InGameRespawn), nameof(ValidPostfix)));
            harmony.Patch(AccessTools.Method(typeof(RespawnScreenViewModel), nameof(RespawnScreenViewModel.ConfirmRespawn)), prefix: new HarmonyMethod(typeof(InGameRespawn), nameof(ConfirmPrefix)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(RespawnScreenViewModel), nameof(RespawnScreenViewModel.HasRespawnPoints)), postfix: new HarmonyMethod(typeof(InGameRespawn), nameof(PointsPostfix)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(RespawnPoint), nameof(RespawnPoint.IsAvailable)),
                postfix: new HarmonyMethod(typeof(InGameRespawn), nameof(PointAvailablePostfix)));
        }
        catch (Exception ex)
        {
            _installFailed = true;
            GameLog.Instance.Warn($"spawn: the game's respawn screen cannot carry the menu ({ex.GetType().Name}: {ex.Message}); the plain spawn list shows it");
        }
    }

    /// <summary>A new spawn: the game's screen gets another chance after a failed one.</summary>
    internal static void Begin() => _screenFailed = false;

    /// <summary>Game thread, just before KeenRespawn opens the game's screen for the pending menu. The previous screen's
    /// additions stop themselves once they are no longer <see cref="_shown"/>.</summary>
    internal static void Opening()
    {
        _expecting = true; _cancelled = false; _picked = null; _confirmed = null; _vm = null; _shown = false;
        _openedMs = MpClock.NowMs();
    }

    /// <summary>The screen opened but never showed our additions (no view, or a view without the expected layout).</summary>
    internal static bool Stalled => _expecting && !_shown && MpClock.NowMs() - _openedMs > 5000;

    /// <summary>Closes the game's screen without a choice (the menu went away, or the overlay takes over).</summary>
    internal static void Cancel()
    {
        _cancelled = true;
        var vm = _vm;
        Dispatcher.UIThread.Post(() => { try { if (vm != null && !vm._optionSelectedTask.Task.IsCompleted) vm.ConfirmRespawn(); } catch (Exception ex) { GameLog.Instance.WarnOnce("respawn-cancel", "spawn: closing the game's respawn screen failed: " + ex.Message); } });
    }

    internal static void Fail(string what, Exception ex)
    {
        if (Fallback) return;
        _screenFailed = true;
        GameLog.Instance.Warn($"spawn: the game's respawn screen could not carry the menu ({what}: {ex.GetType().Name}: {ex.Message}); the plain spawn list shows it");
        Cancel();
    }

    /// <summary>Game thread, once the game's screen answered: the menu card to spawn at, -1 for none (it opens again).</summary>
    internal static int Resolve(RespawnRequestType type)
    {
        _expecting = false;
        var menu = KeenRespawn.Menu;
        var confirmed = _confirmed;
        if (menu == null || _cancelled || confirmed == null) return -1;
        int index = Array.FindIndex(menu.Options, x => Same(x, confirmed));
        GameLog.Instance.Info($"spawn: the game's respawn screen answered {type} ({SpawnGroups.Label(confirmed)}): {(index < 0 ? "no usable card" : index + " " + SpawnGroups.Label(menu.Options[index]))}");
        return index >= 0 && menu.Options[index].Available ? index : -1;
    }

    private static int Target(SpawnMenu menu, RespawnRequestType type, SpawnOption picked, RespawnPoint closest)
    {
        var o = menu.Options;
        if (picked != null) return Array.FindIndex(o, x => Same(x, picked));
        return type switch
        {
            RespawnRequestType.Home => HomeIndex(menu),
            RespawnRequestType.Closest => ClosestIndex(menu, closest),
            _ => Array.FindIndex(o, x => x.Kind == SpawnKind.Suit)
        };
    }

    // The same place across menus: setting a home turns a medbay card into the home card (Kind and Home change).
    private static bool Same(SpawnOption a, SpawnOption b) => a.Name == b.Name && a.Grid == b.Grid && a.Place == b.Place && a.Group == b.Group;

    /// <summary><paramref name="option"/> as the current menu has it (its status may have changed), or null.</summary>
    private static SpawnOption Current(SpawnMenu menu, SpawnOption option) => menu == null || option == null ? null : menu.Options.FirstOrDefault(o => Same(o, option));

    private static int HomeIndex(SpawnMenu menu) => Array.FindIndex(menu.Options, x => x.Home || x.Kind == SpawnKind.Home);

    // The game's nearest point is one of the player's own medbays: matched by block and grid name and distance (both measure
    // from the death point), then by name alone, else our nearest usable one.
    private static int ClosestIndex(SpawnMenu menu, RespawnPoint closest)
    {
        var o = menu.Options;
        if (closest != null)
        {
            bool Named(SpawnOption x) => x.Kind == SpawnKind.Medbay && !x.Home && x.Name == closest.Name && x.Grid == (closest.GridName ?? "");
            int near = Array.FindIndex(o, x => Named(x) && x.Distance >= 0 && Math.Abs(x.Distance - closest.Distance) <= 5);
            if (near >= 0) return near;
            int named = Array.FindIndex(o, Named);
            if (named >= 0) return named;
        }
        int best = -1;
        for (int i = 0; i < o.Length; i++)
            if (o[i].Available && (o[i].Kind == SpawnKind.Medbay || o[i].Home || o[i].Kind == SpawnKind.Home) && (best < 0 || Nearer(o[i], o[best]))) best = i;
        return best;
    }

    private static bool Nearer(SpawnOption a, SpawnOption b) => (a.Distance < 0 ? double.MaxValue : a.Distance) < (b.Distance < 0 ? double.MaxValue : b.Distance);

    private static bool Ours(RespawnScreenViewModel vm) => vm != null && ReferenceEquals(vm, _vm) && !Fallback;

    // A picked extra entry decides the Respawn button (the game's own test only knows Home and Closest).
    private static void ValidPostfix(RespawnScreenViewModel __instance, ref bool __result)
    {
        if (!Ours(__instance) || _picked is not { } picked) return;
        __result = Current(KeenRespawn.Menu, picked) is { Available: true } && !__instance.IsRefreshing && !C.Updating;
    }

    // The game enables Respawn with nothing chosen when it knows no points (first join); our menu always has cards, so the
    // button waits for a real choice (and stays off while only a ship, no destination, is picked).
    private static void PointsPostfix(RespawnScreenViewModel __instance, ref bool __result)
    {
        if (Ours(__instance)) __result = true;
    }

    /// <summary>UI thread: changes the pick and makes the Respawn button ask HasValidSelection again (it changes with IsRefreshing).</summary>
    private static void SetPicked(RespawnScreenViewModel vm, SpawnOption option)
    {
        _picked = option;
        if (vm != null && !vm.IsRefreshing) { vm.IsRefreshing = true; vm.IsRefreshing = false; }
    }

    // The game confirms Default even with nothing chosen when it knows no points; an unusable card is not confirmed.
    private static bool ConfirmPrefix(RespawnScreenViewModel __instance)
    {
        try
        {
            if (!Ours(__instance) || _cancelled) return true;
            var menu = KeenRespawn.Menu;
            if (menu == null) return true;
            if (_confirmed != null) return false;
            if (C.Updating) { Refuse(null); return false; }
            var type = Requested(__instance);
            // The game's own rule: with points to choose from, nothing chosen is not a choice (Default would be the suit).
            if (type == RespawnRequestType.Default && _picked == null && __instance.HasRespawnPoints) { Refuse(null); return false; }
            int index = Target(menu, type, _picked, __instance._respawnPointsData?.ClosestPoint);
            if (index < 0 || !menu.Options[index].Available)
            {
                Refuse(index < 0 ? null : menu.Options[index]);
                return false;
            }
            _confirmed = menu.Options[index];
            return true;
        }
        catch (Exception ex) { GameLog.Instance.WarnOnce("respawn-confirm", "spawn: checking the game's respawn choice failed: " + ex.Message); return true; }
    }


    // The screen model KeenRespawn's open makes; known before its view, so the screen can be closed even without one.
    private static void ModelPostfix(RespawnScreenViewModel __instance)
    {
        if (_expecting && _vm == null) _vm = __instance;
        if (Fallback || !ReferenceEquals(__instance, _vm)) return;
        __instance.PropertyChanged += OnModel;
    }




    // 4.2's respawn screen is a list of options (RespawnOptionViewModel); every card of the host's menu becomes one, and the
    // list item it is answers which card was picked.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RespawnOptionViewModel, SpawnOption> Cards = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RespawnPoint, SpawnOption> HostPoints = new();

    private static void PointAvailablePostfix(RespawnPoint __instance, ref bool __result)
    {
        // The game normally requires a local entity ID here. These points come from
        // the host's menu, and the host validates the choice when it is submitted.
        if (HostPoints.TryGetValue(__instance, out var card))
            __result = Current(KeenRespawn.Menu, card) is { Available: true };
    }

    private static void OnModel(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not RespawnScreenViewModel vm || !Ours(vm)) return;
        if (e.PropertyName == nameof(RespawnScreenViewModel.IsLoadingRespawnPoints) && !vm.IsLoadingRespawnPoints) Dispatcher.UIThread.Post(() => Fill(vm));
        else if (e.PropertyName == nameof(RespawnScreenViewModel.SelectedOption))
            _picked = vm.SelectedOption is { } item && Cards.TryGetValue(item, out var card) ? card : null;
    }

    private static void Fill(RespawnScreenViewModel vm)
    {
        try
        {
            if (!Ours(vm) || KeenRespawn.Menu is not { } menu) return;
            vm.Options.Clear();
            foreach (var card in SpawnCards.Order(menu.Options, o => o))
            {
                if (!card.Available) continue;
                var point = new RespawnPoint { Name = SpawnGroups.Label(card), GridName = card.Grid, Distance = (float)Math.Max(0, card.Distance) };
                HostPoints.Add(point, card);
                var item = vm.Attach(new RespawnOptionViewModel(card.Home ? RespawnRequestType.Home : RespawnRequestType.Default, point,
                    OnlineUi.Raw(SpawnGroups.Label(card)), vm._screenConfiguration.DistanceToYouLabel, vm._factory));
                Cards.Add(item, card);
                vm.Options.Add(item);
            }
            _shown = true;
            GameLog.Instance.Info($"spawn: SE2 Online's menu is in the game's respawn list ({vm.Options.Count} cards)");
        }
        catch (Exception ex) { Fail("filling the respawn list", ex); }
    }

    private static void Refuse(SpawnOption? card)
        => GameLog.Instance.Info(card == null ? "spawn: nothing usable is chosen yet" : $"spawn: {SpawnGroups.Label(card)} cannot be used ({SpawnCards.StatusText(card.Status)})");
}
