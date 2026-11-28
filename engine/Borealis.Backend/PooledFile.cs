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
		using var file = new System.IO.FileStream( path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read, 1, System.IO.FileOptions.SequentialScan );
		length = checked((int)file.Length);
		var buffer = scratch.Rent<byte>( length );
		try
		{
			file.ReadExactly( buffer, 0, length );
			return buffer;
		}
		catch
		{
			scratch.Return( buffer );
			throw;
		}
	}

	/// <summary>Give back an array <see cref="Read"/> returned, to the pools it came from.</summary>
	public static void Return( byte[] buffer, ScratchPools scratch ) => scratch.Return( buffer );
}
