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

	/// <summary>A read of every member of <c>sbox/view_environment.slangh</c>'s cbuffer, summed as floats: its first element and component.</summary>
	static string EveryMember()
	{
		var folder = new DirectoryInfo( AppContext.BaseDirectory );
		while ( folder is not null && !File.Exists( Path.Combine( folder.FullName, "game", "core", "shaders", "sbox", "view_environment.slangh" ) ) ) folder = folder.Parent;
		if ( folder is null ) Missing.Content( "game/core/shaders/sbox/view_environment.slangh isn't above the test" );
		var text = File.ReadAllText( Path.Combine( folder.FullName, "game", "core", "shaders", "sbox", "view_environment.slangh" ) );
		var start = text.IndexOf( "cbuffer ViewEnvironment", StringComparison.Ordinal );
		var body = text[start..text.IndexOf( "};", start, StringComparison.Ordinal )];
		var reads = new List<string>();
		foreach ( System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches( body, @"^\s*(bool|int|uint|float)(\d)?(x\d)?\s+(\w+)\s*(\[[^\]]*\])?\s*;", System.Text.RegularExpressions.RegexOptions.Multiline ) )
		{
			var read = m.Groups[4].Value + (m.Groups[5].Success ? "[0]" : "");
			if ( m.Groups[3].Success ) read += "[0][0]";
			else if ( m.Groups[2].Success ) read += ".x";
			reads.Add( $"(float)( {read} )" );
		}

		Assert.IsTrue( reads.Count > 50, $"found {reads.Count} members in the header" );
		return string.Join( " + ", reads );
	}

	/// <summary>Where a producer's fields aren't at the shader's members of their names, within its block.</summary>
	static List<string> Drift( Type type, (string Attribute, int Offset, int Size) block, Borealis.Source2.Shaders.SpirvMember[] members, ref int matched )
	{
		var problems = new List<string>();
		var fields = BindingChecks.FieldOffsets( type );
		Assert.IsNotNull( fields, $"{type.Name} has a fixed layout" );
		foreach ( var (name, offset) in fields )
		{
			var member = members.FirstOrDefault( m => m.Offset >= block.Offset && m.Offset < block.Offset + block.Size && BindingChecks.SameMember( m.Name, name ) );
			if ( member.Name is null ) continue;
			matched++;
			if ( member.Offset != block.Offset + offset ) problems.Add( $"{block.Attribute}: {type.Name}.{name} is at {block.Offset + offset}, the shader's {member.Name} at {member.Offset}" );
		}

		return problems;
	}

	// ViewConstantsVRData with its wind fields swapped: the same sizes and block starts, other bytes where the shader reads wind
	[StructLayout( LayoutKind.Sequential )]
	struct SwappedWind
	{
		public int VolumetricFogEnabled, GradientFogEnabled, CubemapFogEnabled, SphericalVignetteEnabled;
		public int AmbientOcclusionProxiesEnabled, ReflectionEnabled, Unused0, Unused1;
		public System.Numerics.Vector4 Unused2, Unused3;
		public System.Numerics.Vector4 WindStrengthFreqMulHighStrength, WindDirection;
	}

	// Reads every member of the cbuffer (READ_EVERY_MEMBER, from the header), so the compile keeps each one where it is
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
			Output[id.xy] = float4( READ_EVERY_MEMBER, 0, 0, 1 );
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
			File.WriteAllText( Path.Combine( folder, "shaders", "reads_environment_test.shader" ), ReadsEnvironment.Replace( "READ_EVERY_MEMBER", EveryMember() ) );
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

			// Every producer field whose shader member has its name (g_vWindDirection for WindDirection) is where the member is
			var problems = new List<string>();
			var matched = 0;
			foreach ( var (block, type) in Producers )
				problems.AddRange( Drift( type, ShaderAbi.ViewEnvironmentBlocks.Single( b => b.Attribute == block ), members, ref matched ) );
			Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
			Assert.IsTrue( matched >= 17, $"only {matched} fields matched a member by name; members {string.Join( ",", members.Select( m => m.Name + "@" + m.Offset ) )}" );

			// Two fields of one size swapped keep every size and block start: the field check is what sees it
			var swapped = 0;
			var found = Drift( typeof( SwappedWind ), ShaderAbi.ViewEnvironmentBlocks[0], members, ref swapped );
			Assert.AreEqual( 2, found.Count, string.Join( "\n", found ) );
			Assert.IsTrue( found.All( p => p.Contains( "Wind", StringComparison.Ordinal ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
