using Borealis.Gpu;

namespace BorealisGpuTests;

/// <summary>
/// What a copy of one mip of a texture to a buffer writes (<see cref="CommandList.CopyTextureToBuffer"/>), which the engine's
/// readbacks are sized by: every slice of a volume, each as it was written, and a depth and stencil backing's depth alone,
/// four bytes a texel. Nothing is written past it.
/// </summary>
[TestClass]
public class TextureCopySizeTests : GpuTest
{
	const int Past = 32;

	byte[] Copy( TextureHandle texture, ImageLayout from, int bytes, int mip = 0 )
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = bytes + Past, Memory = MemoryLocation.Readback, Name = "Copy" } );
		Device.Map( buffer ).Fill( 0xCD );
		var list = Device.BeginCommandList( QueueType.Graphics, "Copy" );
		list.Barrier( TextureBarrier.Transition( texture, from, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
		list.CopyTextureToBuffer( texture, mip, 0, buffer );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );
		var read = Device.Map( buffer ).ToArray();
		Device.Destroy( buffer );
		return read;
	}

	[TestMethod]
	public void AVolumesCopyHoldsEverySlice()
	{
		const int Width = 4, Height = 4, Slices = 3;
		var info = TextureInfo.Texture2D( Width, Height, Format.RGBA8Unorm, name: "Volume" );
		info.Dimension = TextureDimension.Texture3D;
		info.Depth = Slices;
		var texture = Device.CreateTexture( info );

		// Each slice its own bytes
		var slice = Width * Height * 4;
		var data = new byte[slice * Slices];
		for ( int z = 0; z < Slices; z++ )
		{
			for ( int i = 0; i < slice; i++ ) data[z * slice + i] = (byte)(z * 64 + i % 64);
		}

		Device.WriteTexture( texture, data );
		var read = Copy( texture, ImageLayout.ShaderRead, data.Length );
		CollectionAssert.AreEqual( data, read[..data.Length], "every slice, each its own" );
		Assert.IsTrue( read[data.Length..].All( b => b == 0xCD ), "nothing past them" );

		Device.WaitIdle();
		Device.Destroy( texture );
	}

	/// <summary>Cleared to depth 0.25 and stencil 7, a 5x3 D32S8 copies 60 bytes, each texel 0.25 as a float, and nothing past.</summary>
	[TestMethod]
	public void ADepthStencilCopyIsItsDepthAlone()
	{
		const int Width = 5, Height = 3;
		var texture = Device.CreateTexture( TextureInfo.RenderTarget( Width, Height, Format.D32FloatS8Uint, name: "Depth and stencil" ) );
		var clear = Device.BeginCommandList( QueueType.Graphics, "Clear depth" );
		clear.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		clear.ClearTexture( texture, depth: 0.25f, stencil: 7 );
		Device.Wait( Device.Submit( clear ) );

		var bytes = Width * Height * 4;
		var read = Copy( texture, ImageLayout.CopyDestination, bytes );
		Assert.IsTrue( read[bytes..].All( b => b == 0xCD ), "four bytes a texel: nothing past them" );
		var depths = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( read.AsSpan( 0, bytes ) ).ToArray();
		CollectionAssert.AreEqual( Enumerable.Repeat( 0.25f, Width * Height ).ToArray(), depths, "the depth it was cleared to, each texel" );

		Device.WaitIdle();
		Device.Destroy( texture );
	}
}
