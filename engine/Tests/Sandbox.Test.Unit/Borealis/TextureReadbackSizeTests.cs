using Borealis.Gpu;

namespace BorealisTests;

/// <summary>A texture's readback on Borealis.Gpu is the bytes its copy to a buffer writes.</summary>
[TestClass]
public class TextureReadbackSizeTests
{
	/// <summary>
	/// A readback is what the copy writes: rows of blocks when compressed, a part block rounding up, every slice of a volume.
	/// It was sized texels times block bytes, sixteen times what a 4x4 BC2 block copies.
	/// </summary>
	[TestMethod]
	public void ReadbacksAreTheBytesTheCopyWrites()
	{
		Assert.AreEqual( 16, BorealisGpuRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 4, 4, Format.BC2Unorm ) ), "one BC2 block" );
		Assert.AreEqual( 64, BorealisGpuRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 5, 6, Format.BC2Unorm ) ), "5x6: 2x2 blocks" );
		Assert.AreEqual( 8, BorealisGpuRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 3, 1, Format.BC1Unorm ) ), "3x1: one BC1 block" );
		Assert.AreEqual( 5 * 3 * 4, BorealisGpuRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 5, 3, Format.RGBA8Unorm ) ), "uncompressed: texels" );

		var volume = TextureInfo.Texture2D( 8, 4, Format.RGBA8Unorm );
		volume.Dimension = TextureDimension.Texture3D;
		volume.Depth = 3;
		Assert.AreEqual( 8 * 4 * 4 * 3, BorealisGpuRenderBackend.ReadbackBytes( volume ), "every slice of a volume" );
	}
}
