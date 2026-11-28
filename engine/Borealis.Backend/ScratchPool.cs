using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// The scratch arrays of LOD and meshlet builds and the cache reads around them (<see cref="ScratchPool{T}"/>), kept between
/// uses and let go once nothing has rented any for a while. Each backend device has its own (<see cref="BackendDevice.Scratch"/>),
/// so two devices in one process don't share their builders' arrays; <see cref="Shared"/> is for builds with no device (the
/// resource compiler's cooking, tests). Kept in <c>ArrayPool&lt;T&gt;.Shared</c>, Construct's load left about 240 MB there
/// for minutes: that pool lets go only on full collections, and slowly.
/// </summary>
public sealed class ScratchPools
{
	/// <summary>Seconds without a rent after which <see cref="TrimIdle"/> lets the kept arrays go.</summary>
	public const double IdleSeconds = 3;

	/// <summary>The pools of builds with no device.</summary>
	public static ScratchPools Shared { get; } = new();

	/// <summary>Bytes of returned arrays kept for the next rent at most, across every element type (512 MiB).</summary>
	public long MaxKeptBytes { get; set; } = 512L << 20;

	internal long keptBytes, lastRentTicks;

	/// <summary>Bytes of arrays kept now, for tests and stats.</summary>
	public long KeptBytes => Interlocked.Read( ref keptBytes );

	// Each element type's pool, by its index (ScratchType<T>), made as it's first used
	object[] pools = [];
	readonly Lock adding = new();

	/// <summary>The pool of <typeparamref name="T"/> arrays.</summary>
	internal ScratchPool<T> Of<T>()
	{
		var index = ScratchType<T>.Index;
		var all = Volatile.Read( ref pools );
		if ( index < all.Length && all[index] is ScratchPool<T> pool ) return pool;
		lock ( adding )
		{
			all = pools;
			if ( index < all.Length && all[index] is ScratchPool<T> made ) return made;
			var grown = new object[Math.Max( index + 1, all.Length )];
			Array.Copy( all, grown, all.Length );
			var added = new ScratchPool<T>( this );
			grown[index] = added;
			Volatile.Write( ref pools, grown );
			return added;
		}
	}

	/// <summary>An array of at least <paramref name="length"/> elements from the <typeparamref name="T"/> pool (<see cref="ScratchPool{T}.Rent"/>).</summary>
	internal T[] Rent<T>( int length ) => Of<T>().Rent( length );

	/// <summary>Give back an array from <see cref="Rent{T}"/> (<see cref="ScratchPool{T}.Return"/>).</summary>
	internal void Return<T>( T[] array ) => Of<T>().Return( array );

	/// <summary>Let the kept arrays go once nothing has been rented for <paramref name="seconds"/>. Cheap enough for every frame.</summary>
	public void TrimIdle( double seconds = IdleSeconds )
	{
		if ( Interlocked.Read( ref keptBytes ) == 0 ) return;
		if ( System.Diagnostics.Stopwatch.GetElapsedTime( Volatile.Read( ref lastRentTicks ) ).TotalSeconds < seconds ) return;
		Clear();
	}

	/// <summary>Let every kept array go.</summary>
	public void Clear()
	{
		foreach ( var pool in Volatile.Read( ref pools ) ) (pool as IScratchPool)?.Clear();
	}
}

/// <summary>An element type's pool, cleared without knowing its type.</summary>
internal interface IScratchPool
{
	void Clear();
}

/// <summary>A small number per element type, where its pool is in each <see cref="ScratchPools"/>.</summary>
internal static class ScratchType
{
	internal static int next = -1;
}

/// <inheritdoc cref="ScratchType"/>
internal static class ScratchType<T>
{
	public static readonly int Index = Interlocked.Increment( ref ScratchType.next );
}

/// <summary>
/// Scratch arrays of <typeparamref name="T"/> for LOD and meshlet builds: rented, given back, and kept for the next rent
/// within <see cref="ScratchPools.MaxKeptBytes"/> until <see cref="ScratchPools.TrimIdle"/> lets them go. Sizes round up
/// to a power of two; past <see cref="LargestPooled"/> elements they're made each time. Any thread.
/// </summary>
internal sealed class ScratchPool<T> : IScratchPool
{
	const int SmallestShift = 4, LargestShift = 28;

	/// <summary>The most elements an array kept between uses has.</summary>
	public const int LargestPooled = 1 << LargestShift;

	readonly ScratchPools owner;
	readonly Stack<T[]>[] free;

	internal ScratchPool( ScratchPools owner )
	{
		this.owner = owner;
		free = new Stack<T[]>[LargestShift - SmallestShift + 1];
		for ( int i = 0; i < free.Length; i++ ) free[i] = new Stack<T[]>();
	}

	static long BytesOf( T[] array ) => (long)array.Length * Unsafe.SizeOf<T>();

	static int ShiftOf( int length ) => Math.Max( BitOperations.Log2( (uint)Math.Max( length, 1 ) - 1 ) + 1, SmallestShift );

	/// <summary>An array of at least <paramref name="length"/> elements, its contents undefined. Give it back with <see cref="Return"/>.</summary>
	public T[] Rent( int length )
	{
		if ( length > LargestPooled ) return GC.AllocateUninitializedArray<T>( length );

		Volatile.Write( ref owner.lastRentTicks, System.Diagnostics.Stopwatch.GetTimestamp() );
		var shift = ShiftOf( length );
		var stack = free[shift - SmallestShift];
		lock ( stack )
		{
			if ( stack.TryPop( out var kept ) )
			{
				Interlocked.Add( ref owner.keptBytes, -BytesOf( kept ) );
				return kept;
			}
		}

		return GC.AllocateUninitializedArray<T>( 1 << shift );
	}

	/// <summary>An array from <see cref="Rent"/> is no longer used: kept for the next rent while there's room.</summary>
	public void Return( T[] array )
	{
		if ( array is null || array.Length > LargestPooled || array.Length < 1 << SmallestShift || !BitOperations.IsPow2( array.Length ) ) return;
		var bytes = BytesOf( array );
		if ( Interlocked.Add( ref owner.keptBytes, bytes ) > owner.MaxKeptBytes )
		{
			Interlocked.Add( ref owner.keptBytes, -bytes );
			return;
		}

		var stack = free[BitOperations.Log2( (uint)array.Length ) - SmallestShift];
		lock ( stack ) stack.Push( array );
	}

	public void Clear()
	{
		foreach ( var stack in free )
		{
			lock ( stack )
			{
				while ( stack.TryPop( out var array ) ) Interlocked.Add( ref owner.keptBytes, -BytesOf( array ) );
			}
		}
	}
}
