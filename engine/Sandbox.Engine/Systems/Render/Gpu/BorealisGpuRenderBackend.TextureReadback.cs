using Borealis.Gpu;
using System.Collections.Concurrent;
using GpuFormat = Borealis.Gpu.Format;

namespace Sandbox;

/// <summary>
/// Texture readbacks: ones that wait (<see cref="Texture.GetPixels(int)"/> and the rest), and ones that don't, for recording
/// the screen.
/// </summary>
internal sealed partial class BorealisGpuRenderBackend
{
	// The readback buffer reads that wait share, kept up to KeptPixelReadback bytes; larger reads make one of their own
	BufferHandle pixelReadback;
	long pixelReadbackSize;
	const long KeptPixelReadback = 4 << 20;

	/// <summary>
	/// A rectangle of one mip and slice (an array layer, a cube face, a volume's slice) of a texture's backing, after
	/// everything submitted so far, converted on the CPU into the engine format asked for: what Source 2 reads back, in
	/// every format the engine makes textures in, compressed and depth ones too. The same size only, and not inside a block,
	/// which hasn't been submitted. Waits for the GPU, as Source 2's read does.
	/// </summary>
	public override unsafe bool ReadPixels( Texture texture, NativeRect source, int slice, int mip, NativeRect destination, IntPtr data, ImageFormat format, int stride )
	{
		FromMain();
		if ( list is not null ) return false;
		if ( source.w != destination.w || source.h != destination.h || source.w <= 0 || source.h <= 0 ) return false;

		var handle = TextureOf( texture );
		var info = gpu.InfoOf( handle );
		if ( mip < 0 ) return false;

		var pixel = NativeEngine.ImageLoader.GetMemRequired( 1, 1, 1, 1, format );
		if ( pixel <= 0 ) return false;
		stride = stride > 0 ? stride : destination.w * pixel;

		// A material's texture streams: its image holds the mips drawn so far, the finest of them smaller than the texture.
		// The texture's mip is the image's that many down; a finer one is read from the file, or scaled up from the image's
		// finest where the file doesn't hold it (a web-streamed texture's prefix)
		var missing = MipsShort( texture.Width, info.Width );
		if ( mip < missing )
		{
			if ( info.Dimension != TextureDimension.Texture2D || info.Samples > 1 || slice < 0 || slice >= ArrayLayersOf( info ) ) return false;
			return ReadStreamedFromFile( texture, source, slice, mip, destination, data, format, pixel, stride )
				|| ReadScaledUp( handle, info, source, slice, mip - missing, destination, data, format, pixel, stride );
		}

		mip -= missing;
		var volume = info.Dimension == TextureDimension.Texture3D;
		var slices = volume ? Math.Max( info.Depth >> mip, 1 ) : ArrayLayersOf( info );
		if ( mip >= info.Mips || slice < 0 || slice >= slices || info.Samples > 1 ) return false;
		if ( ReadFormatOf( info.Format ) is not { } read ) return false;

		int width = Math.Max( info.Width >> mip, 1 ), height = Math.Max( info.Height >> mip, 1 );
		if ( source.x < 0 || source.y < 0 || source.x + source.w > width || source.y + source.h > height ) return false;

		// The copy holds every slice of a volume: refused before anything's allocated or submitted when one buffer can't hold
		// it (a 1024x1024x512 RGBA8 volume's 2 GiB), however small the slice read
		if ( ReadbackBytes( info, mip ) is not { } size ) return false;
		var sliceBytes = size / (volume ? slices : 1);

		var readback = AcquirePixelReadback( size, out var kept );
		try
		{
			var bytes = ReadTextureToBuffer( handle, readback, mip, volume ? 0 : slice )
				.Slice( (int)(volume ? sliceBytes * slice : 0), (int)sliceBytes );
			return CopyPixels( bytes, read.Format, info.Format.IsCompressed(), width, height, source, destination, data, format, pixel, stride );
		}
		finally
		{
			if ( !kept ) gpu.Destroy( readback );
		}
	}

	/// <summary>
	/// How many mips finer than its image's finest a texture has: a streamed material texture's image holds only the mips
	/// drawn so far. 0 for an image the texture's size.
	/// </summary>
	internal static int MipsShort( int textureWidth, int imageWidth )
	{
		var shift = 0;
		while ( shift < 16 && Math.Max( imageWidth << shift, 1 ) < textureWidth ) shift++;
		return shift;
	}

	/// <summary>
	/// A rectangle of a streamed material texture's mip its image doesn't hold, read from its compiled file: false when the
	/// file doesn't hold that mip either (a web-streamed texture's prefix) or it isn't a streamed texture.
	/// </summary>
	unsafe bool ReadStreamedFromFile( Texture texture, NativeRect source, int slice, int mip, NativeRect destination, IntPtr data, ImageFormat format, int pixel, int stride )
	{
		if ( MaterialTextureOf( texture )?.Stream is not { Path: { } path } ) return false;

		Borealis.Source2.Materials.TextureFile file = null;
		try
		{
			file = Borealis.Backend.TextureStreamer.ReadMips( files, path, mip );
			if ( file is null || mip >= file.Mips || mip < file.TopMip || slice >= file.Slices ) return false;
			if ( ImageFormatOf( file.Format ) is not { } stored ) return false;

			int width = Math.Max( file.Width >> mip, 1 ), height = Math.Max( file.Height >> mip, 1 );
			var sliceBytes = file.Format.RowPitch( width ) * file.Format.Rows( height );
			return CopyPixels( file.Mip( mip ).Slice( sliceBytes * slice, sliceBytes ), stored, file.Format.IsCompressed(), width, height, source, destination, data, format, pixel, stride );
		}
		catch ( Exception e ) when ( e is System.IO.IOException or System.IO.InvalidDataException )
		{
			return false;
		}
		finally
		{
			file?.Release();
		}
	}

	/// <summary>
	/// A rectangle of a mip finer than an image holds (<paramref name="below"/> mips finer than its finest, negative), each
	/// texel the nearest of the image's finest mip: what's resident, at the size asked for.
	/// </summary>
	unsafe bool ReadScaledUp( TextureHandle handle, in TextureInfo info, NativeRect source, int slice, int below, NativeRect destination, IntPtr data, ImageFormat format, int pixel, int stride )
	{
		if ( ReadFormatOf( info.Format ) is not { } read || ReadbackBytes( info ) is not { } size ) return false;

		var shift = -below;
		var finest = new NativeRect { x = 0, y = 0, w = info.Width, h = info.Height };
		var bytes = info.Width * info.Height * pixel;
		var whole = System.Buffers.ArrayPool<byte>.Shared.Rent( bytes );
		var readback = AcquirePixelReadback( size, out var kept );
		try
		{
			fixed ( byte* into = whole )
			{
				if ( !CopyPixels( ReadTextureToBuffer( handle, readback, 0, slice ).Slice( 0, size ), read.Format, info.Format.IsCompressed(), info.Width, info.Height, finest, finest, (IntPtr)into, format, pixel, info.Width * pixel ) ) return false;
			}

			int width = info.Width << shift, height = info.Height << shift;
			if ( source.x < 0 || source.y < 0 || source.x + source.w > width || source.y + source.h > height ) return false;

			for ( int y = 0; y < source.h; y++ )
			{
				var row = new Span<byte>( (byte*)data + (long)(destination.y + y) * stride + (long)destination.x * pixel, source.w * pixel );
				var from = ((source.y + y) >> shift) * info.Width;
				for ( int x = 0; x < source.w; x++ )
					whole.AsSpan( (from + ((source.x + x) >> shift)) * pixel, pixel ).CopyTo( row.Slice( x * pixel, pixel ) );
			}

			return true;
		}
		finally
		{
			System.Buffers.ArrayPool<byte>.Shared.Return( whole );
			if ( !kept ) gpu.Destroy( readback );
		}
	}

	BufferHandle AcquirePixelReadback( long size, out bool kept )
	{
		kept = size <= KeptPixelReadback;
		if ( !kept ) return gpu.CreateBuffer( new BufferInfo { Size = size, Memory = MemoryLocation.Readback, Name = "Pixel readback" } );

		if ( pixelReadbackSize < size )
		{
			var capacity = Math.Min( Math.Max( size, 64 << 10 ), KeptPixelReadback );
			var buffer = gpu.CreateBuffer( new BufferInfo { Size = capacity, Memory = MemoryLocation.Readback, Name = "Pixel readback" } );
			if ( pixelReadback.IsValid ) gpu.Destroy( pixelReadback );
			pixelReadback = buffer;
			pixelReadbackSize = capacity;
		}

		return pixelReadback;
	}

	Span<byte> ReadTextureToBuffer( TextureHandle handle, BufferHandle readback, int mip = 0, int layer = 0 )
	{
		SubmitUploads();
		var copy = gpu.BeginCommandList( QueueType.Graphics, "Readback" );
		context.Begin( copy );
		context.CopyToBuffer( handle, readback, mip, layer );
		context.Finish();
		using ( Sandbox.Rendering.RenderSync.Readback( "Texture.GetPixels" ) ) gpu.Wait( gpu.Submit( copy ) );
		return gpu.Map( readback );
	}

	/// <summary>
	/// The engine form of what a backing's copy to a buffer holds, for converting it, and its bytes a texel (per block when
	/// compressed); null for formats with none. A depth backing copies its depth alone: a float, or 16 bits.
	/// </summary>
	static (ImageFormat Format, int Texel)? ReadFormatOf( GpuFormat format ) => format switch
	{
		GpuFormat.D32Float or GpuFormat.D32FloatS8Uint => (ImageFormat.R32F, 4),
		GpuFormat.D16Unorm => (ImageFormat.R16, 2),
		_ => ImageFormatOf( format ) is { } engine ? (engine, format.BytesPerBlock()) : null,
	};

	// Callbacks return buffers here regardless of the capture size at completion.
	readonly ConcurrentQueue<BufferHandle> returnedTextureReadBuffers = new();
	readonly Queue<BufferHandle> textureReadBuffers = new();
	int textureReadSize;

	void RecycleTextureReadBuffers()
	{
		while ( returnedTextureReadBuffers.TryDequeue( out var buffer ) )
		{
			if ( gpu.SizeOf( buffer ) == textureReadSize ) textureReadBuffers.Enqueue( buffer );
			else gpu.Destroy( buffer );
		}
	}

	void DestroyTextureReadBuffers()
	{
		while ( textureReadBuffers.TryDequeue( out var buffer ) ) gpu.Destroy( buffer );
		while ( returnedTextureReadBuffers.TryDequeue( out var returned ) ) gpu.Destroy( returned );
	}

	/// <summary>
	/// Bytes a copy of one mip of one layer to a buffer writes (<see cref="Borealis.Gpu.CommandList.CopyTextureToBuffer"/>):
	/// rows tightly packed, of blocks when compressed (a part block rounds up), a depth backing's depth alone
	/// (<see cref="ReadFormatOf"/>: four bytes a texel for D32S8, not eight), every slice of a volume. In long: a large
	/// volume's are past int.
	/// </summary>
	internal static long CopyBytes( in TextureInfo info, int mip = 0 )
	{
		int width = Math.Max( info.Width >> mip, 1 ), height = Math.Max( info.Height >> mip, 1 );
		var slice = info.Format.IsDepth()
			? (long)width * height * (ReadFormatOf( info.Format )?.Texel ?? info.Format.BytesPerBlock())
			: (long)info.Format.RowPitch( width ) * info.Format.Rows( height );
		return slice * (info.Dimension == TextureDimension.Texture3D ? Math.Max( info.Depth >> mip, 1 ) : 1);
	}

	/// <summary>The bytes of a readback of one mip (<see cref="CopyBytes"/>), or null past what one buffer read back here can hold.</summary>
	internal static int? ReadbackBytes( in TextureInfo info, int mip = 0 ) => CopyBytes( info, mip ) is var bytes && bytes <= int.MaxValue ? (int)bytes : null;

	/// <summary>
	/// Read mip 0 of <paramref name="texture"/> back without waiting: copied to a readback buffer at this point of the block
	/// being recorded, and handed to <paramref name="callback"/> on a worker once the GPU has done it, as
	/// <see cref="ReadBufferAsync"/> hands back buffers. Its bytes are the texture's format, rows tightly packed.
	/// </summary>
	internal void ReadTextureAsync( Texture texture, AsyncGPUReadback.BufferReadDelegate callback )
	{
		_ = Recording;
		var handle = TextureOf( texture );
		var info = gpu.InfoOf( handle );
		if ( ReadbackBytes( info ) is not { } size )
		{
			Log.Warning( $"Can't read back {texture.ResourceName ?? "a texture"}: {info.Width}x{info.Height}x{info.Depth} {info.Format} is past what one readback holds" );
			return;
		}

		if ( size != textureReadSize )
		{
			while ( textureReadBuffers.TryDequeue( out var old ) ) gpu.Destroy( old );
			textureReadSize = size;
		}
		if ( textureReadBuffers.Count == 0 ) RecycleTextureReadBuffers();

		var readback = new Readback
		{
			Buffer = textureReadBuffers.TryDequeue( out var free ) ? free : gpu.CreateBuffer( new BufferInfo { Size = size, Memory = MemoryLocation.Readback, Name = "Texture readback" } ),
			Size = size,
			Callback = callback,
			Frame = gpu.FrameNumber,
			ReturnTo = returnedTextureReadBuffers,
		};

		context.CopyToBuffer( handle, readback.Buffer );
		blockReadbacks.Add( readback );
	}
}
