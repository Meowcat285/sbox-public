using Borealis.Backend;
using Borealis.Gpu;
using System.IO;
using System.Runtime.InteropServices;

namespace BorealisGpuTests;

/// <summary>
/// The view environment (the view set's one cbuffer) is laid out from one description (<c>ShaderAbi.ViewEnvironmentBlocks</c>):
/// every struct that fills a block is the block's size, and the shader's cbuffer, compiled here, has each block where the
/// description puts it and is the description's size. A block that drifted was cut short or zero-filled without a word.
/// </summary>
[TestClass]
public class ViewEnvironmentTests : GpuTest
{
	static readonly (string Block, Type Struct)[] Producers =
	[
		("PerViewConstantBufferVR_t", typeof( Borealis.Gpu.ViewEnvironment.ViewConstantsVRData )),
		("ViewLightingConfigV2", typeof( Borealis.Gpu.ViewEnvironment.LightingConfigData )),
		("DirectionalLightCB", typeof( Borealis.Shadows.GPUDirectionalLight )),
		("ClusteredLightingConstants", typeof( Borealis.Features.LightBinnerFeature.ClusterConstants )),
		("FogConstants", typeof( Borealis.Gpu.FogConstants )),
	];

	[TestMethod]
	public void EveryBlockIsFilledByAStructOfItsSize()
	{
		CollectionAssert.AreEqual( ShaderAbi.ViewEnvironmentBlocks.Select( b => b.Attribute ).ToArray(), Producers.Select( p => p.Block ).ToArray(), "every block has its struct" );
		foreach ( var (block, type) in Producers )
		{
			var size = ShaderAbi.ViewEnvironmentBlocks.Single( b => b.Attribute == block ).Size;
			Assert.AreEqual( size, Marshal.SizeOf( type ), $"{type.Name} fills {block}" );
		}

		var last = ShaderAbi.ViewEnvironmentBlocks[^1];
		Assert.IsTrue( ShaderAbi.ViewEnvironmentLookupsOffset >= last.Offset + last.Size );
		Assert.AreEqual( ShaderAbi.ViewEnvironmentLookupsOffset + 16, ShaderAbi.ViewEnvironmentSize );
	}

	// Reads one member of each block, so each block's first member is kept
	const string ReadsEnvironment = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		#include "sbox/view.slangh"
		#include "sbox/view_environment.slangh"
		RWTexture2D<float4> Output < Attribute( "Output" ); >;
		[numthreads( 1, 1, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			Output[id.xy] = float4( g_bFogTypeEnabled ) + float4( NumLights ) + float4( BakedLightIndexMapping[id.x] ) + g_DirectionalLightColor + ClusterCounts + FogControl + float4( g_vViewLookupIndices );
		}
		#endif
		""";

	[TestMethod]
	[TestCategory( "Slow" )]
	public void TheShadersCbufferFollowsTheDescription()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-view-environment-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			File.WriteAllText( Path.Combine( folder, "shaders", "reads_environment_test.shader" ), ReadsEnvironment );
			using var backend = new BackendDevice( Device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend );
			var shader = backend.Shaders.Load( "shaders/reads_environment_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );
			var compute = drawer.Variant( shader, new ShaderAttributes() ).Compute;

			var environment = compute.Reflection.Blocks.Single( b => b.Set == ShaderAbi.ViewSet && b.Binding == ShaderAbi.ConstantBuffer( 0 ) );
			var members = environment.Members;
			var end = members.Max( m => m.Offset + m.Size );
			Assert.AreEqual( ShaderAbi.ViewEnvironmentSize, (end + 15) & ~15, "the cbuffer's size" );

			var firsts = new[] { "g_bFogTypeEnabled", "NumLights", "g_DirectionalLightColor", "ClusterCounts", "FogControl" };
			for ( int i = 0; i < firsts.Length; i++ )
			{
				var block = ShaderAbi.ViewEnvironmentBlocks[i];
				Assert.AreEqual( block.Offset, members.Single( m => m.Name == firsts[i] ).Offset, $"{block.Attribute} starts with {firsts[i]}" );
			}

			Assert.AreEqual( ShaderAbi.ViewEnvironmentLookupsOffset, members.Single( m => m.Name == "g_vViewLookupIndices" ).Offset );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
