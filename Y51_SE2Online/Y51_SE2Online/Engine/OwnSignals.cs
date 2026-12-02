using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Utils;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Memory;
using Keen.VRage.Library.Reflection;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.Data;
using Keen.VRage.Multiplayer.Replay;
using Keen.VRage.Multiplayer.Replications.InProcess;
using Keen.VRage.Multiplayer.Sessions;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.Engine;

/// <summary>How one signal argument sits in the game's command buffer, and so how it crosses.</summary>
internal enum ArgKind : byte
{
	/// <summary>A null object reference.</summary>
	Null = 0,
	/// <summary>An object reference (a class, a struct with references, a boxed value): serialized by its type's own serializer.</summary>
	Object = 1,
	/// <summary>An unmanaged value written inline: serialized by its type's serializer, written back as its bytes.</summary>
	Inline = 2,
	/// <summary>An unmanaged nullable written inline; the value (if any) as <see cref="Inline"/>.</summary>
	Nullable = 3,
	/// <summary>A definition, by its id.</summary>
	Definition = 4,
	/// <summary>A span of unmanaged elements, serialized as an array and written back as the span's bytes.</summary>
	Span = 5,
	/// <summary>An entity, by its network id (written back as an object reference).</summary>
	Entity = 6,
}

/// <summary>One argument: its kind, its value, and the declared type the command buffer layout needs for inline values.</summary>
internal readonly record struct OwnArg(ArgKind Kind, object? Value, Type? Inline = null);

/// <summary>One recorded signal: the game's signal key (its replay trampoline's name) and its arguments in order.</summary>
internal sealed class OwnSignal(string name, OwnArg[] args)
{
	public readonly string Name = name;
	public readonly OwnArg[] Args = args;

	/// <summary>The entity the signal is raised on (the first argument).</summary>
	public object? Target => Args.Length > 0 ? Args[0].Value : null;

	/// <summary>Whether every entity the signal names has a network id (else no peer could resolve it). An entity inside a
	/// SkipOnReplicationFail counts too: without an id it is written as -1, which reads as an empty reference instead of
	/// skipping the signal as the wrapper asks.</summary>
	public bool NamesOnly(OwnIds ids)
	{
		foreach (OwnArg arg in Args)
		{
			if (arg.Kind == ArgKind.Entity && !Named(ids, arg.Value!)) return false;
			if (arg.Kind == ArgKind.Object && arg.Value is Keen.VRage.Multiplayer.Replications.FailureStrategies.ISkipOnReplicationFail
				&& Keen.VRage.Multiplayer.Replications.FailureStrategies.ReplicationFailureStrategyHelpers.GetWrappedValue(arg.Value) is { } inner
				&& (inner as Entity ?? (inner as Component)?.Entity) is { } wrapped && !Named(ids, wrapped)) return false;
		}
		return true;
	}

	private static bool Named(OwnIds ids, object entity) => ids.TryGetId(entity) != null || ids.TryGetRetiredId(entity) != null;
}

/// <summary>
/// Reads a command buffer's signals into <see cref="OwnSignal"/>s and writes received ones back into a command buffer,
/// through the game's own per-signal reader table (the replay recorder's) and command layout. The values are SE2 Online's
/// to carry; nothing of the game's network transport is involved.
/// </summary>
internal sealed class OwnSignals : IFrameSerializer
{
	private static readonly Lazy<(ReplicationCommandBuffer.ReplayTable<FrameSerializerRef> Read, Dictionary<string, SignalInfo> Write)> Tables =
		new(ReplayRecorderTableBuilder.BuildReaderTables, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

	private readonly List<OwnSignal> _frame = new();
	private readonly List<OwnArg> _args = new();
	private string? _name;
	private bool _recording;

	public long Discarded;

	/// <summary>Every signal of a command buffer this side would forward, in order.</summary>
	public List<OwnSignal> Record(ReplicationCommandBuffer buffer)
	{
		_frame.Clear();
		_recording = true;
		try
		{
			var context = new FrameSerializerRef(this);
			buffer.Replay(ref context, Tables.Value.Read);
			return new List<OwnSignal>(_frame);
		}
		finally
		{
			_recording = false;
			_frame.Clear();
			Clear();
		}
	}

	/// <summary>Whether this game knows the signal (a newer or modded peer may raise one it lacks).</summary>
	public static bool Knows(string name) => Tables.Value.Write.ContainsKey(name);

	/// <summary>
	/// Writes the signal into the buffer in the game's command layout; false when this game has no such signal or the
	/// arguments are not exactly what the game's own writer for it takes (count, kind and type of each), so a peer's bytes
	/// can never make the command buffer read past a command or another command out of it.
	/// </summary>
	public static bool Write(ReplicationCommandBuffer buffer, OwnSignal signal)
	{
		if (!Tables.Value.Write.TryGetValue(signal.Name, out SignalInfo info) || !Shapes.Fits(signal)) return false;
		int size = 8;
		foreach (OwnArg arg in signal.Args) size += SizeOf(arg);
		ref byte target = ref buffer.AllocWriteBuffer(size);
		nint offset = 0;
		CBMarshal.Write(ref target, ref offset, size, info.CommandEnumValue);
		CBMarshal.Write(ref target, ref offset, size, info.SignalId);
		foreach (OwnArg arg in signal.Args)
		{
			switch (arg.Kind)
			{
			case ArgKind.Null:
				CBMarshal.WriteObject(ref target, ref offset, size, buffer, null);
				break;
			case ArgKind.Object:
			case ArgKind.Definition:
			case ArgKind.Entity:
				CBMarshal.WriteObject(ref target, ref offset, size, buffer, arg.Value);
				break;
			case ArgKind.Inline:
			case ArgKind.Nullable:
				Raw.Write(ref target, ref offset, size, arg);
				break;
			case ArgKind.Span:
				Raw.WriteArray(ref target, ref offset, size, (Array)arg.Value!);
				break;
			default:
				throw new InvalidOperationException("unknown argument kind " + arg.Kind);
			}
		}
		return true;
	}

	private static int SizeOf(OwnArg arg) => arg.Kind switch
	{
		ArgKind.Null or ArgKind.Object or ArgKind.Definition or ArgKind.Entity => CBMarshal.OBJECT_PAYLOAD_SIZE,
		ArgKind.Inline or ArgKind.Nullable => Raw.SizeOf(arg),
		ArgKind.Span => checked(ReplicationCommandBuffer.BlittableSpanPayload.GetPayloadSize(default) + Raw.SizeOfArray((Array)arg.Value!)),
		_ => throw new InvalidOperationException("unknown argument kind " + arg.Kind),
	};

	[ThreadStatic] private static ReplicationCommandBuffer _replayBuffer;

	/// <summary>Replays one signal into the session (scene thread), as the game replays its own inbound signals; false when
	/// this game has no such signal.</summary>
	public static bool Replay(OwnHost host, OwnSignal signal)
	{
		var buffer = _replayBuffer;
		if (buffer != null) _replayBuffer = null;
		else Singleton<PoolManager>.Instance.Borrow(out buffer);
		try
		{
			if (!Write(buffer, signal)) return false;
			var context = new ReplayContextRef(host.Replay, host.IsServer);
			buffer.Replay(ref context, host.Core.ReplayTable);
			return true;
		}
		finally
		{
			buffer.Clear();
			if (_replayBuffer == null) _replayBuffer = buffer;
			else Singleton<PoolManager>.Instance.Return(buffer);
		}
	}

	// --- IFrameSerializer: the game's reader table hands every forwarded signal's arguments here ---

	public bool StartSignal(string signalName, Entity owningEntity)
	{
		_name = signalName;
		_args.Clear();
		return false;
	}

	public void SetStorage(IRecordingStorage recording) { }

	public void ClearStorage() { }

	private static readonly ConcurrentDictionary<Type, bool> SerializableCache = new();

	private static bool IsSerializable(Type type) => SerializableCache.GetOrAdd(type, static t => ReplicatedDataValidator.IsSerializable(t));

	private static class ArgTraits<T>
	{
		public static readonly Type Underlying = Nullable.GetUnderlyingType(typeof(T));
		public static readonly bool IsNullable = Underlying != null;
		public static readonly bool IsValueType = typeof(T).IsValueType;
		public static readonly bool IsUnmanaged = Raw.IsUnmanaged(typeof(T));
	}

	public bool AddArgument<T>(in T value)
	{
		Type declared = typeof(T);
		if (ArgTraits<T>.IsValueType && !ArgTraits<T>.IsNullable)
		{
			if (!IsSerializable(declared)) return Refuse("argument of type " + declared.FullName);
			_args.Add(ArgTraits<T>.IsUnmanaged ? new OwnArg(ArgKind.Inline, value, declared) : new OwnArg(ArgKind.Object, value));
			return true;
		}
		object boxed = value;
		Type type = ArgTraits<T>.IsNullable
			? (boxed != null ? ArgTraits<T>.Underlying : declared)
			: (boxed?.GetType() ?? declared);
		if (!IsSerializable(type)) return Refuse("argument of type " + type.FullName);
		if (ArgTraits<T>.IsNullable)
		{
			if (ArgTraits<T>.IsUnmanaged) { _args.Add(new OwnArg(ArgKind.Nullable, boxed, declared)); return true; }
			_args.Add(boxed == null ? new OwnArg(ArgKind.Null, null) : new OwnArg(ArgKind.Object, boxed));
			return true;
		}
		if (boxed == null) { _args.Add(new OwnArg(ArgKind.Null, null)); return true; }
		if (boxed is Definition definition) { _args.Add(new OwnArg(ArgKind.Definition, definition)); return true; }
		if (boxed is Entity entity) { _args.Add(new OwnArg(ArgKind.Entity, entity)); return true; }
		_args.Add(new OwnArg(ArgKind.Object, boxed));
		return true;
	}

	bool IFrameSerializer.AddArgument<T>(in T value) => AddArgument(in value);

	// Only the game's in-process data signal carries a payload, and it never crosses to another game.
	public bool AddPayload(int typeId, ReadOnlySpan<byte> bytes) => Refuse("payload");

	public bool AddSpanPayload<T>(ReadOnlySpan<T> value) where T : unmanaged
	{
		if (!IsSerializable(typeof(T[]))) return Refuse("span of " + typeof(T).FullName);
		_args.Add(new OwnArg(ArgKind.Span, value.ToArray(), typeof(T)));
		return true;
	}

	public void Serialize()
	{
		if (_recording && _name != null) _frame.Add(new OwnSignal(_name, _args.ToArray()));
		Clear();
	}

	public void Discard()
	{
		Discarded++;
		Clear();
	}

	public void Deserialize(ReplicationCommandBuffer buffer, string signalName, List<object?> arguments)
		=> throw new NotSupportedException("SE2 Online writes signals with OwnSignals.Write");

	private bool Refuse(string what)
	{
		GameLog.Instance.WarnOnce("own-signal-refused-" + _name + what, $"engine: signal {Short(_name)} has a {what} that cannot cross; it stays on this side");
		return false;
	}

	private void Clear()
	{
		_name = null;
		_args.Clear();
	}

	public static string Short(string? name) => name == null ? "?" : name.StartsWith("Replay_", StringComparison.Ordinal) ? name[7..].Replace("_Trampoline", "") : name;

	/// <summary>The parameters of the game's own writer of each signal (its [Command] trampoline): what a received signal must match.</summary>
	internal static class Shapes
	{
		private enum ParamKind : byte { Never, Span, UnmanagedNullable, ManagedNullable, UnmanagedValue, ManagedValue, Reference }

		private readonly record struct ParamShape(ParamKind Kind, Type Expected);

		private sealed record SignalShape(Type[] Types, ParamShape[] Params);

		private static volatile Dictionary<string, SignalShape> _byName;
		private static readonly object Gate = new();

		public static long Refused;

		public static Type[] Of(string signal) => ShapeOf(signal)?.Types;

		private static SignalShape ShapeOf(string signal)
		{
			var map = _byName;
			if (map != null && map.TryGetValue(signal, out var shape)) return shape;
			lock (Gate)
			{
				map = _byName ??= Build();
				if (map.TryGetValue(signal, out shape)) return shape;
				// A module loaded since (a mod) may have brought it.
				if (!Knows(signal)) return null;
				_byName = map = Build();
				return map.GetValueOrDefault(signal);
			}
		}

		private static Dictionary<string, SignalShape> Build()
		{
			var table = new Dictionary<string, SignalShape>(StringComparer.Ordinal);
			foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
			{
				if (assembly.IsDynamic) continue;
				Module[] modules;
				try { modules = assembly.GetModules(); }
				catch (Exception) { continue; }
				foreach (var module in modules)
				{
					Type writers;
					try { writers = module.GetCustomAttribute<Keen.VRage.Multiplayer.Replications.ReplicationCommandBufferModule>()?.WritersReadersType; }
					catch (Exception) { continue; }
					if (writers == null) continue;
					foreach (var method in writers.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
					{
						if (!method.Name.StartsWith("Write_", StringComparison.Ordinal) || !method.Name.EndsWith("_Trampoline", StringComparison.Ordinal)
							|| !method.IsDefined(typeof(Keen.VRage.DCS.Contracts.CommandAttribute), false)) continue;
						// (Sync properties take their value as `in T`: the command layout is the same as for T.)
						var rawParams = method.GetParameters();
						var types = new Type[rawParams.Length];
						var shapes = new ParamShape[rawParams.Length];
						for (int i = 0; i < rawParams.Length; i++)
						{
							var pt = rawParams[i].ParameterType;
							if (pt.IsByRef) pt = pt.GetElementType()!;
							types[i] = pt;
							shapes[i] = Classify(pt);
						}
						table["Replay_" + method.Name["Write_".Length..]] = new SignalShape(types, shapes);
					}
				}
			}
			return table;
		}

		private static ParamShape Classify(Type parameter)
		{
			if (parameter.IsByRefLike && parameter.IsGenericType)
			{
				var definition = parameter.GetGenericTypeDefinition();
				return definition == typeof(ReadOnlySpan<>) || definition == typeof(Span<>)
					? new ParamShape(ParamKind.Span, parameter.GetGenericArguments()[0])
					: new ParamShape(ParamKind.Never, parameter);
			}
			if (Nullable.GetUnderlyingType(parameter) is { } inner)
				return Raw.IsUnmanaged(inner)
					? new ParamShape(ParamKind.UnmanagedNullable, parameter)
					: new ParamShape(ParamKind.ManagedNullable, inner);
			if (parameter.IsValueType)
				return new ParamShape(Raw.IsUnmanaged(parameter) ? ParamKind.UnmanagedValue : ParamKind.ManagedValue, parameter);
			return new ParamShape(ParamKind.Reference, parameter);
		}

		/// <summary>Whether every argument is what the writer's parameter at its place takes.</summary>
		public static bool Fits(OwnSignal signal)
		{
			var shape = ShapeOf(signal.Name);
			bool fits = shape != null && shape.Params.Length == signal.Args.Length;
			for (int i = 0; fits && i < shape.Params.Length; i++) fits = Fits(in shape.Params[i], signal.Args[i]);
			if (!fits && System.Threading.Interlocked.Increment(ref Refused) == 1)
				GameLog.Instance.Warn($"engine: a signal ({Short(signal.Name)}) did not have the arguments the game's signal takes; refused (further ones counted)");
			return fits;
		}

		private static bool Fits(in ParamShape shape, OwnArg arg) => shape.Kind switch
		{
			ParamKind.Span => arg.Kind == ArgKind.Span && arg.Inline == shape.Expected,
			ParamKind.UnmanagedNullable => arg.Kind == ArgKind.Nullable && arg.Inline == shape.Expected,
			ParamKind.ManagedNullable => arg.Kind == ArgKind.Null || arg.Kind == ArgKind.Object && arg.Value?.GetType() == shape.Expected,
			ParamKind.UnmanagedValue => arg.Kind == ArgKind.Inline && arg.Value?.GetType() == shape.Expected,
			ParamKind.ManagedValue => arg.Kind == ArgKind.Object && arg.Value?.GetType() == shape.Expected,
			ParamKind.Reference => arg.Kind switch
			{
				ArgKind.Null => true,
				ArgKind.Object or ArgKind.Entity or ArgKind.Definition => shape.Expected.IsInstanceOfType(arg.Value),
				_ => false,
			},
			_ => false,
		};
	}

	/// <summary>Raw bytes of unmanaged values, as the command buffer stores them inline.</summary>
	internal static class Raw
	{
		private delegate void BufferValueWriter(ref byte target, ref nint offset, int size, object boxed);
		private delegate void BufferArrayWriter(ref byte target, ref nint offset, int size, Array array);

		private static readonly ConcurrentDictionary<Type, bool> Unmanaged = new();
		private static readonly ConcurrentDictionary<Type, int> Sizes = new();
		private static readonly ConcurrentDictionary<Type, BufferValueWriter> DirectWriters = new();
		private static readonly ConcurrentDictionary<Type, BufferArrayWriter> DirectArrayWriters = new();
		private static readonly ConcurrentDictionary<Type, Func<object, byte[]>> Writers = new();
		private static readonly ConcurrentDictionary<Type, Func<Array, byte[]>> ArrayWriters = new();
		private static readonly MethodInfo ValueDef = typeof(Raw).GetMethod(nameof(ValueBytes), BindingFlags.Static | BindingFlags.NonPublic)!;
		private static readonly MethodInfo NullableDef = typeof(Raw).GetMethod(nameof(NullableBytes), BindingFlags.Static | BindingFlags.NonPublic)!;
		private static readonly MethodInfo ArrayDef = typeof(Raw).GetMethod(nameof(ArrayBytes), BindingFlags.Static | BindingFlags.NonPublic)!;
		private static readonly MethodInfo ValueSizeDef = typeof(Raw).GetMethod(nameof(ValueSize), BindingFlags.Static | BindingFlags.NonPublic)!;
		private static readonly MethodInfo NullableSizeDef = typeof(Raw).GetMethod(nameof(NullableSize), BindingFlags.Static | BindingFlags.NonPublic)!;
		private static readonly MethodInfo WriteValueDef = typeof(Raw).GetMethod(nameof(WriteValue), BindingFlags.Static | BindingFlags.NonPublic)!;
		private static readonly MethodInfo WriteNullableDef = typeof(Raw).GetMethod(nameof(WriteNullable), BindingFlags.Static | BindingFlags.NonPublic)!;
		private static readonly MethodInfo WriteArrayDef = typeof(Raw).GetMethod(nameof(WriteArray), BindingFlags.Static | BindingFlags.NonPublic)!;

		/// <summary>A value type without references (what the game's command layout writes inline).</summary>
		public static bool IsUnmanaged(Type type) => Unmanaged.GetOrAdd(type, static t =>
		{
			var inner = Nullable.GetUnderlyingType(t) ?? t;
			return inner.IsValueType && !(bool)typeof(RuntimeHelpers).GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences))!.MakeGenericMethod(inner).Invoke(null, null)!;
		});

		private static int TypeSize(Type declared) => Sizes.GetOrAdd(declared, static t =>
		{
			var inner = Nullable.GetUnderlyingType(t);
			var method = inner != null ? NullableSizeDef.MakeGenericMethod(inner) : ValueSizeDef.MakeGenericMethod(t);
			return (int)method.Invoke(null, null)!;
		});

		public static int SizeOf(OwnArg arg)
		{
			Type declared = arg.Inline ?? throw new InvalidOperationException("an inline argument without its type");
			return TypeSize(declared);
		}

		public static int SizeOfArray(Array array)
		{
			Type element = array.GetType().GetElementType() ?? throw new InvalidOperationException("a span argument without an element type");
			return checked(array.Length * TypeSize(element));
		}

		public static void Write(ref byte target, ref nint offset, int size, OwnArg arg)
		{
			Type declared = arg.Inline ?? throw new InvalidOperationException("an inline argument without its type");
			DirectWriters.GetOrAdd(declared, static t =>
			{
				var inner = Nullable.GetUnderlyingType(t);
				var method = inner != null ? WriteNullableDef.MakeGenericMethod(inner) : WriteValueDef.MakeGenericMethod(t);
				return method.CreateDelegate<BufferValueWriter>();
			})(ref target, ref offset, size, arg.Value);
		}

		public static void WriteArray(ref byte target, ref nint offset, int size, Array array)
		{
			DirectArrayWriters.GetOrAdd(array.GetType().GetElementType()!, static t =>
				WriteArrayDef.MakeGenericMethod(t).CreateDelegate<BufferArrayWriter>())(ref target, ref offset, size, array);
		}

		public static byte[] Of(OwnArg arg)
		{
			Type declared = arg.Inline ?? throw new InvalidOperationException("an inline argument without its type");
			return Writers.GetOrAdd(declared, static t =>
			{
				var inner = Nullable.GetUnderlyingType(t);
				var method = inner != null ? NullableDef.MakeGenericMethod(inner) : ValueDef.MakeGenericMethod(t);
				return method.CreateDelegate<Func<object, byte[]>>();
			})(arg.Value);
		}

		public static byte[] OfArray(Array array) => ArrayWriters.GetOrAdd(array.GetType().GetElementType()!, static t => ArrayDef.MakeGenericMethod(t).CreateDelegate<Func<Array, byte[]>>())(array);

		private static int ValueSize<T>() where T : struct => Unsafe.SizeOf<T>();

		private static int NullableSize<T>() where T : struct => Unsafe.SizeOf<T?>();

		private static void WriteValue<T>(ref byte target, ref nint offset, int size, object boxed) where T : struct
		{
			T value = boxed is T v ? v : default;
			CBMarshal.WriteDynamic(ref target, ref offset, size, MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)));
		}

		private static void WriteNullable<T>(ref byte target, ref nint offset, int size, object boxed) where T : struct
		{
			T? value = boxed is T v ? v : null;
			CBMarshal.WriteDynamic(ref target, ref offset, size, MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T?, byte>(ref value), Unsafe.SizeOf<T?>()));
		}

		private static void WriteArray<T>(ref byte target, ref nint offset, int size, Array array) where T : struct
			=> ReplicationCommandBuffer.BlittableSpanPayload.Serialize(ref target, ref offset, size, MemoryMarshal.AsBytes(((T[])array).AsSpan()));

		private static byte[] ValueBytes<T>(object boxed) where T : struct
		{
			T value = boxed is T v ? v : default;
			return MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)).ToArray();
		}

		private static byte[] NullableBytes<T>(object boxed) where T : struct
		{
			T? value = boxed is T v ? v : null;
			return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<T?, byte>(ref value), Unsafe.SizeOf<T?>()).ToArray();
		}

		private static byte[] ArrayBytes<T>(Array array) where T : struct => MemoryMarshal.AsBytes(((T[])array).AsSpan()).ToArray();
	}
}
