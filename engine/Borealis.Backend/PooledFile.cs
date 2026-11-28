namespace Borealis.Backend;

/// <summary>
/// A file read whole into an array from a <see cref="ScratchPools"/>, for caches that copy what they keep out of it: reading them with
/// File.ReadAllBytes made each read's bytes garbage. Give the array back with <see cref="Return"/>.
/// </summary>
internal static class PooledFile
{
	/// <summary>The file at <paramref name="path"/> in a pooled array, its first <paramref name="length"/> bytes.</summary>
	public static byte[] Read( string path, out int length, ScratchPools scratch )
	{
		// A handle and positioned reads: a FileStream is three objects more a read
		using var file = System.IO.File.OpenHandle( path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read, System.IO.FileOptions.SequentialScan );
		length = checked((int)System.IO.RandomAccess.GetLength( file ));
		var buffer = scratch.Rent<byte>( length );
		try
		{
			for ( int read = 0; read < length; )
			{
				var got = System.IO.RandomAccess.Read( file, buffer.AsSpan( read, length - read ), read );
				if ( got <= 0 ) throw new System.IO.EndOfStreamException( $"{path} ended while it was read" );
				read += got;
			}

			return buffer;
		}
		catch
		{
			scratch.Return( buffer );
			throw;
		}
	}

	/// <summary>
	/// A cache entry's file, <c>folder/ke/key.bin</c> (the key's first two characters a folder), made as one string: the stores
	/// look up every model's entries as the model is made, the first seconds after a load among them.
	/// </summary>
	public static string CachePath( string folder, string key ) => string.Create( folder.Length + key.Length + 8, (folder, key), static ( span, state ) =>
	{
		var (folder, key) = state;
		folder.CopyTo( span );
		var at = folder.Length;
		span[at++] = System.IO.Path.DirectorySeparatorChar;
		key.AsSpan( 0, 2 ).CopyTo( span[at..] );
		at += 2;
		span[at++] = System.IO.Path.DirectorySeparatorChar;
		key.CopyTo( span[at..] );
		at += key.Length;
		".bin".CopyTo( span[at..] );
	} );

	/// <summary>Give back an array <see cref="Read"/> returned, to the pools it came from.</summary>
	public static void Return( byte[] buffer, ScratchPools scratch ) => scratch.Return( buffer );
}
