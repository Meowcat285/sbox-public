using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// A standalone module's stage in its GPU-driven form has no <c>$Globals</c> (docs/reference/borealis-standalone-modules.md,
/// "The GPU-driven form"): one that reads it fails to compile, naming the stage, its combos and the members read, rather
/// than reading zeros; the classic form of the same stage, and <c>ProcessVertex</c> with the tangent frame's encoding set
/// from the draw, compile. Compiles only; no device.
/// </summary>
[TestClass]
public class GpuDrivenGlobalsTests
{
	static (SlangCompiler Compiler, string Shaders) Compiler()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "gpu_driven.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var shaders = Path.Combine( core, "shaders" );
		return (new SlangCompiler( native, [shaders] ), shaders);
	}

	// An unlit module (game/templates/unlit.shader) with a GPU-driven vertex stage that calls ProcessVertex; READS_GLOBALS
	// makes it scale positions by a material value and an attribute
	const string Module = """
		#include "sbox/pass.slangh"
		Mode( Forward );
		#include "sbox/common_features.slangh"
		#include "sbox/shared.slangh"
		struct VertexInput
		{
			#include "sbox/common_vertex_input.slangh"
		};
		struct PixelInput
		{
			#include "sbox/common_pixel_input.slangh"
		};
		#if ( PROGRAM == VFX_PROGRAM_VS )
		#include "sbox/vertex.slangh"
		GpuDrivenVariant( 1 );
		#if READS_GLOBALS
		float g_flScale < Default( 2.0 ); >;
		float g_flWobble < Attribute( "TestWobble" ); >;
		#endif
		PixelInput Shaded( VertexInput i )
		{
			PixelInput o = ProcessVertex( i );
		#if READS_GLOBALS
			o.vPositionWs *= g_flScale + g_flWobble;
		#endif
			return FinalizeVertex( o );
		}
		#if ( BOREALIS_GPU_DRIVEN )
		#include "sbox/gpu_driven.slangh"
		struct GpuDrivenOutput
		{
			nointerpolation uint nDraw : BOREALIS_DRAW;
			nointerpolation uint2 vIds : BOREALIS_VERTEX;
			PixelInput o;
		};
		[shader( "vertex" )] GpuDrivenOutput MainVs( uint nVertex : SV_VulkanVertexID, uint nInstance : SV_VulkanInstanceID )
		{
			uint2 vInstance = BorealisGpuDrivenInstance( nInstance );
			uint4 vDraw = BorealisGpuDrivenDraw( vInstance.y );
			g_bUncompressedTangentFrame = BorealisGpuDrivenUncompressedTangentFrame( vDraw );
			VertexInput i = (VertexInput)0;
			i.vPositionOs = asfloat( BorealisGpuDrivenFetch( vDraw.x, 0, nVertex, true ).xyz );	// POSITION
			i.vNormalOs = asfloat( BorealisGpuDrivenFetch( vDraw.x, 48, nVertex, true ) );		// NORMAL
			i.vTexCoord = asfloat( BorealisGpuDrivenFetch( vDraw.x, 80, nVertex, true ).xy );	// TEXCOORD0
			i.nBoneIndex = BorealisGpuDrivenFetch( vDraw.x, 32, nVertex, false ).x;			// BLENDINDICES
			i.nInstanceTransformID = vInstance.x;
			GpuDrivenOutput o;
			o.o = Shaded( i );
			o.nDraw = vInstance.y;
			o.vIds = BorealisGpuDrivenIds( nInstance, nVertex );
			return o;
		}
		#else
		[shader( "vertex" )] PixelInput MainVs( VertexInput i ) { return Shaded( i ); }
		#endif
		#endif
		#if ( PROGRAM == VFX_PROGRAM_PS )
		[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0 { return 1; }
		#endif
		""";

	static Dictionary<string, int> Values( PassModule module, int gpuDriven, int readsGlobals )
	{
		var values = module.Combos( StageKind.Vertex ).ToDictionary( c => c.Name, c => c.Min );
		values[PassModule.GpuDrivenCombo] = gpuDriven;
		values["READS_GLOBALS"] = readsGlobals;
		return values;
	}

	/// <summary>A GPU-driven vertex stage reading $Globals fails, naming the stage, its combos and what it reads.</summary>
	[TestMethod]
	public void AGpuDrivenStageReadingGlobalsIsAnError()
	{
		var (compiler, shaders) = Compiler();
		var module = PassModule.FromText( Path.Combine( shaders, "gpu_driven_globals_test.shader" ), Module, [shaders] );
		Assert.IsTrue( module.HasGpuDriven( StageKind.Vertex ) );

		var error = Assert.ThrowsException<ShaderCompileException>( () => compiler.CompilePass( module, StageKind.Vertex, Values( module, 1, 1 ) ) );
		StringAssert.Contains( error.Errors, "MainVs (Vertex" );
		StringAssert.Contains( error.Errors, "BOREALIS_GPU_DRIVEN=1" );
		StringAssert.Contains( error.Errors, "READS_GLOBALS=1" );
		StringAssert.Contains( error.Errors, "reads $Globals (g_flScale, g_flWobble)", "the members read, ProcessVertex's tangent frame flag not among them" );

		// The classic form reads them from its constant buffer
		var classic = compiler.CompilePass( module, StageKind.Vertex, Values( module, 0, 1 ) );
		Assert.IsTrue( classic.Stage.Globals.Members.Any( m => m.Name == "g_flScale" ) );
	}

	/// <summary>
	/// ProcessVertex in a GPU-driven stage reads no $Globals once the stage sets the tangent frame's encoding from the draw;
	/// its classic form still reads it as the UncompressedTangentFrame attribute.
	/// </summary>
	[TestMethod]
	public void ProcessVertexHasAGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		var module = PassModule.FromText( Path.Combine( shaders, "gpu_driven_globals_test.shader" ), Module, [shaders] );

		var gpuDriven = compiler.CompilePass( module, StageKind.Vertex, Values( module, 1, 0 ) );
		Assert.IsFalse( gpuDriven.Stage.Bindings.Any( b => b.Kind == BindingKind.Globals ), "no $Globals binding" );

		var classic = compiler.CompilePass( module, StageKind.Vertex, Values( module, 0, 0 ) );
		Assert.IsTrue( classic.Stage.Globals.Members.Any( m => m.Name == "g_bUncompressedTangentFrame" && m.Annotations?.Attribute == "UncompressedTangentFrame" ) );
	}

	/// <summary>
	/// Every GPU-driven form the engine's own modules declare (depth_only's today) compiles in every combination its offline
	/// compile makes: none reads $Globals.
	/// </summary>
	[TestMethod]
	public void CoreGpuDrivenFormsReadNoGlobals()
	{
		var (compiler, shaders) = Compiler();
		var checkedForms = 0;
		var problems = new List<string>();
		foreach ( var file in Directory.EnumerateFiles( shaders, "*.shader" ) )
		{
			var text = File.ReadAllText( file );
			if ( !text.Contains( "GpuDrivenVariant", StringComparison.Ordinal ) || ShaderDeclaration.KindOf( text ) != ShaderModuleKind.Pass ) continue;
			var module = PassModule.Read( file, [shaders] );
			foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel } )
			{
				foreach ( var values in SlangCompiler.OfflineCombinations( module, stage ).Where( v => v.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1 ) )
				{
					checkedForms++;
					try
					{
						compiler.CompilePass( module, stage, values );
					}
					catch ( ShaderCompileException e )
					{
						problems.Add( e.Errors );
					}
				}
			}
		}

		Assert.IsTrue( checkedForms > 0, "depth_only has GPU-driven forms" );
		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
	}
	// A package's vertex program, as its compiled file embeds it, taking a system value inside its input struct
	const string InstanceVertexProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
			uint nTestInstance : SV_InstanceID;
		};
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/vertex.hlsl"
		PixelInput MainVs( VertexInput i )
		{
			PixelInput o = ProcessVertex( i );
			if ( i.nTestInstance == 7u ) o.vPositionWs += 1.0;
			return FinalizeVertex( o );
		}
		""";

	const string PlainVertexProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
		};
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/vertex.hlsl"
		PixelInput MainVs( VertexInput i )
		{
			return FinalizeVertex( ProcessVertex( i ) );
		}
		""";

	// A package's pixel program reading a material texture array
	const string ArrayPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		SamplerState g_sTestSampler < Filter( ANISO ); AddressU( WRAP ); AddressV( WRAP ); >;
		Texture2D g_tLayers[2];
		float4 MainPs( PixelInput i ) : SV_Target0
		{
			return g_tLayers[0].Sample( g_sTestSampler, i.vTextureCoords.xy ) + g_tLayers[1].Sample( g_sTestSampler, i.vTextureCoords.xy );
		}
		""";

	const string PlainPixelProgram = """
		#include "system.fxc"
		#include "common/shared.hlsl"
		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};
		#include "common/pixel.hlsl"
		float4 MainPs( PixelInput i ) : SV_Target0 { return 1; }
		""";

	static PassModule Converted( string shaders, string name, string vertex, string pixel )
	{
		var text = PassConverter.FromEmbedded( new Dictionary<string, string> { ["VFX_PROGRAM_VS"] = vertex, ["VFX_PROGRAM_PS"] = pixel }, [], name );
		Assert.IsTrue( EmbeddedGpuDriven.Generates( text ), "the converter gives it a GPU-driven form to try" );
		return PassModule.FromText( Path.Combine( shaders, name + ".shader" ), text, [shaders] );
	}

	static Dictionary<string, int> GpuDrivenValues( PassModule module, StageKind stage, int gpuDriven )
	{
		var values = module.Combos( stage ).ToDictionary( c => c.Name, c => c.Min );
		values[PassModule.GpuDrivenCombo] = gpuDriven;
		return values;
	}

	/// <summary>
	/// A converted package's vertex stage that reads a draw system value from a member of its input struct (as the terrain
	/// conversion's EmbeddedInstanceId does), which <see cref="EmbeddedGpuDriven.Refuse"/> doesn't see in <c>MainVs</c>'s
	/// parameters, has no GPU-driven form: its compile fails naming the value, rather than the form reading zero for it. Its
	/// classic stage compiles, and one without it has a GPU-driven form.
	/// </summary>
	[TestMethod]
	public void AConvertedStageReadingADrawSystemValueHasNoGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		var module = Converted( shaders, "embedded_instance_test", InstanceVertexProgram, PlainPixelProgram );
		Assert.IsNotNull( compiler.CompilePass( module, StageKind.Vertex, GpuDrivenValues( module, StageKind.Vertex, 0 ) ).Stage.Spirv, "the classic stage compiles" );
		var error = Assert.ThrowsException<ShaderCompileException>( () => compiler.CompilePass( module, StageKind.Vertex, GpuDrivenValues( module, StageKind.Vertex, 1 ) ) );
		StringAssert.Contains( error.Errors, "SV_InstanceID" );

		var plain = Converted( shaders, "embedded_plain_test", PlainVertexProgram, PlainPixelProgram );
		Assert.IsNotNull( compiler.CompilePass( plain, StageKind.Vertex, GpuDrivenValues( plain, StageKind.Vertex, 1 ) ).Stage.Spirv, "without it, the GPU-driven form compiles" );
	}

	/// <summary>
	/// A converted package's pixel stage reading a material texture array has no GPU-driven form: a material record has no
	/// slots for one, so it stayed bound by a bucket's first material for every material of the bucket. Its compile fails
	/// naming the array.
	/// </summary>
	[TestMethod]
	public void AConvertedStageReadingATextureArrayHasNoGpuDrivenForm()
	{
		var (compiler, shaders) = Compiler();
		var module = Converted( shaders, "embedded_array_test", PlainVertexProgram, ArrayPixelProgram );
		Assert.IsNotNull( compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 0 ) ).Stage.Spirv, "the classic stage compiles" );
		var error = Assert.ThrowsException<ShaderCompileException>( () => compiler.CompilePass( module, StageKind.Pixel, GpuDrivenValues( module, StageKind.Pixel, 1 ) ) );
		StringAssert.Contains( error.Errors, "g_tLayers[2] is an array" );
	}
}

