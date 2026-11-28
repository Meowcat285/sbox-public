using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// A pass module compiled without Slang's uniformity check (<see cref="SlangCompiler.Unvalidated"/>, what the device does for
/// a package shader's embedded source) makes the same SPIR-V as with it, <c>asDynamicUniform</c> included. Compiles only; no device.
/// </summary>
[TestClass]
public class UncheckedCompileTests
{
	const string Vertex = """
		#include "system.fxc"
		#include "common.fxc"
		struct VS_INPUT { float3 vPositionOs : POSITION < Semantic( PosXyz ); >; float2 vUv : TEXCOORD0 < Semantic( LowPrecisionUv ); >; };
		struct PS_INPUT { float4 vPositionPs : SV_Position; float2 vUv : TEXCOORD0; };
		PS_INPUT MainVs( VS_INPUT i )
		{
			PS_INPUT o;
			o.vPositionPs = Position3WsToPs( i.vPositionOs );
			o.vUv = i.vUv;
			return o;
		}
		""";

	// A wave-uniform promise the check would verify, as the engine's lighting makes for env maps
	const string Pixel = """
		#include "system.fxc"
		#include "common.fxc"
		#include "common/classes/Bindless.hlsl"
		struct PS_INPUT { float4 vPositionPs : SV_Position; float2 vUv : TEXCOORD0; };
		int g_nChosen < Default( 3 ); >;
		float4 MainPs( PS_INPUT i ) : SV_Target0
		{
			Texture2D chosen = Bindless::GetTexture2D( asDynamicUniform( UniformIndex( g_nChosen ) ) );
			return chosen.Load( int3( 0, 0, 0 ) );
		}
		""";

	[TestMethod]
	public void UncheckedMakesTheSameSpirv()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "legacy", "sbox", "embedded_end.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var shaders = Path.Combine( core, "shaders" );

		var text = PassConverter.FromEmbedded( new Dictionary<string, string> { ["VFX_PROGRAM_VS"] = Vertex, ["VFX_PROGRAM_PS"] = Pixel }, [], "unchecked_compile" );
		var module = PassModule.FromText( Path.Combine( Path.GetTempPath(), "unchecked_compile.shader" ), text, [shaders] );
		var checkedCompiler = new SlangCompiler( native, [shaders] );
		var uncheckedCompiler = new SlangCompiler( native, [shaders] ) { Unvalidated = path => path == module.Path };
		foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel } )
		{
			var expected = checkedCompiler.CompilePass( module, stage, new Dictionary<string, int>() ).Stage.Spirv;
			var made = uncheckedCompiler.CompilePass( module, stage, new Dictionary<string, int>() ).Stage.Spirv;
			CollectionAssert.AreEqual( expected, made, $"{stage}: unchecked SPIR-V differs" );
		}

		// Without the identity in its place, Slang's emitter refuses asDynamicUniform's marker: what Unchecked is for
		CollectionAssert.DoesNotContain( SlangRequest.Arguments( [], new Dictionary<string, string>(), false, true, validateUniformity: false ), "-validate-uniformity" );
		StringAssert.StartsWith( SlangCompiler.Unchecked( "x" ), "#define asDynamicUniform( x ) ( x )" );
	}
}
