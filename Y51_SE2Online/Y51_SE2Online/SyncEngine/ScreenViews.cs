using System;
using System.Collections.Generic;
using HarmonyLib;
using Keen.Game2.Client.UI.Library;
using Keen.VRage.Library.Reflection;
using Keen.VRage.Library.Utils;
using Keen.VRage.UI.Screens;
using Keen.VRage.UI.Views;

namespace Y51_SE2Online.SyncEngine;

/// <summary>SE2 4.2 finds a screen's view from its view model's [ViewFor] attribute in the game's own assemblies; SE2 Online's
/// screens share view models, so the view is named for the one call that opens it.</summary>
internal static class ScreenViews
{
	private static readonly AccessTools.FieldRef<ViewForIndexer, Dictionary<Type, Type>> ViewModelToView = AccessTools.FieldRefAccess<ViewForIndexer, Dictionary<Type, Type>>("_viewModelToView");

	public static IObservableDisposable CreateScreen<TScreen>(this SharedUIComponent shared, ScreenViewModel viewModel, bool showCursor = false, ScreenLayer screenLayer = ScreenLayer.Normal)
		where TScreen : ScreenView
	{
		var map = ViewModelToView(MetadataIndexerBase<ViewForIndexer>.Instance);
		Type key = viewModel.GetType();
		bool had = map.TryGetValue(key, out Type? previous);
		map[key] = typeof(TScreen);
		try { return shared.CreateScreen(viewModel, showCursor, screenLayer); }
		finally
		{
			if (had) map[key] = previous!;
			else map.Remove(key);
		}
	}
}
