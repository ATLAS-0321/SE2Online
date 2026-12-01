using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Keen.VRage.Multiplayer.Replications;
using Keen.VRage.Multiplayer.Replications.FailureStrategies;
using Keen.VRage.Library.UI;
using Keen.VRage.Multiplayer.Transport;

namespace Y51_SE2Online.Engine;

/// <summary>SE2 4.2 dropped ReplicationFailureStrategyHelpers and ObservableObjectReplicationDeltas; the parts SE2 Online's story and signal writers use.</summary>
internal static class FailureStrategy
{
	private static readonly ConcurrentDictionary<Type, (ReplicationFailureStrategy Strategy, Type Wrapped, FieldInfo? Value)> _info = new();

	public static void GetStrategy(Type wrapperType, out ReplicationFailureStrategy strategy, out Type wrapped)
	{
		var info = Info(wrapperType);
		strategy = info.Strategy;
		wrapped = info.Wrapped;
	}

	public static object? GetWrappedValue(object boxedWrapper) => Info(boxedWrapper.GetType()).Value?.GetValue(boxedWrapper);

	private static (ReplicationFailureStrategy Strategy, Type Wrapped, FieldInfo? Value) Info(Type type) => _info.GetOrAdd(type, static t =>
	{
		ReplicationFailureStrategy? strategy = typeof(ISkipOnReplicationFail).IsAssignableFrom(t) ? ReplicationFailureStrategy.Skip
			: typeof(INullOnReplicationFail).IsAssignableFrom(t) ? ReplicationFailureStrategy.Null
			: typeof(IThrowOnReplicationFail).IsAssignableFrom(t) ? ReplicationFailureStrategy.Throw
			: null;
		if (strategy == null) return (ReplicationFailureStrategy.Throw, t, null);
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		FieldInfo? field = t.GetField("_value", Fields) ?? t.GetField("Value", Fields);
		return (strategy.Value, field?.FieldType ?? t, field);
	});

	/// <summary>Whether a captured story field is a delta carrier holding a replicated reference the other side has no id for.</summary>
	public static bool ContainsUnpairedReplicatedReference(object? value, IReplicationSerializationContext pairings) => value switch
	{
		ReplicatedObjectRef r => r.Value != null && !pairings.TryGetId(r.Value).HasValue,
		ReplicatedCollectionRef c => c.Value != null && !pairings.TryGetId(c.Value).HasValue,
		ReplicatedValue { Value: ObservableObject or IObservedCollection } v => !pairings.TryGetId(v.Value).HasValue,
		ReplicatedCollectionChange { NewItems: { } items } => AnyUnpaired(items, pairings),
		_ => false,
	};

	private static bool AnyUnpaired(IList items, IReplicationSerializationContext pairings)
	{
		foreach (object item in items)
			if (item is ObservableObject or IObservedCollection && !pairings.TryGetId(item).HasValue) return true;
		return false;
	}
}
