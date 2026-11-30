using Editor;
using System;
using System.Collections.Generic;
using System.IO;

namespace EditorTests;

/// <summary>
/// A material's special dependency on what it reads of its shader (<see cref="SlangMaterialCompiler.ShaderFingerprint"/>): an
/// edit to the shader's code alone keeps it, while one to a header the shader includes that changes what the material reads
/// moves it, as does a header found in front of the one it read. A root whose path has the name's separator in it reads.
/// </summary>
[TestClass, DoNotParallelize]
public class MaterialShaderDependencyTests
{
	const string Module = """
		#include "lib/inputs.slangh"
		struct PS_INPUT { float4 vPositionPs : SV_Position; };
		[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT i ) { PS_INPUT o; o.vPositionPs = float4( i.vPositionOs, 1 ); return o; }
		[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { return 1; }
		""";

	// The vertex inputs, which a material reads for the model compiler (its VSInputSignature)
	static string Header( string uv ) => $"struct VS_INPUT {{ float3 vPositionOs : POSITION < Semantic( PosXyz ); >; float2 vUv : TEXCOORD0 < Semantic( {uv} ); >; }};\n";

	[TestMethod]
	public void WhatAMaterialReadsOfItsShaderAndHeaders()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"material-dependency-{Guid.NewGuid():N}" );
		var first = Path.Combine( folder, "first|root" );
		var second = Path.Combine( folder, "second" );
		Directory.CreateDirectory( Path.Combine( first, "shaders" ) );
		Directory.CreateDirectory( Path.Combine( second, "shaders", "lib" ) );
		Directory.CreateDirectory( Path.Combine( second, "shaders", "test" ) );
		var check = SlangMaterialCompiler.SourcesCheckMs;
		SlangMaterialCompiler.SourcesCheckMs = 0;
		try
		{
			// In a folder of its own: its header is found in the roots' shaders, the first root's in front
			var module = Path.Combine( second, "shaders", "test", "dependency_test.shader" );
			File.WriteAllText( module, Module );
			File.WriteAllText( Path.Combine( second, "shaders", "lib", "inputs.slangh" ), Header( "LowPrecisionUv" ) );
			List<string> roots = [first, second];
			var features = new Dictionary<string, int>();

			var (name, fingerprint) = SlangMaterialCompiler.ShaderDependency( module, roots, features, out var sources );
			Assert.AreEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ), "unchanged" );
			Assert.AreEqual( 5, name.Split( '|' ).Length, $"the root's separator is escaped ({name})" );

			// Code alone: the material reads the same
			File.WriteAllText( module, Module.Replace( "return 1;", "return 0.5;" ) );
			Assert.AreEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ), "a code edit keeps it" );

			// The header's vertex input: what it reads changes though the shader's own text doesn't
			File.WriteAllText( Path.Combine( second, "shaders", "lib", "inputs.slangh" ), Header( "LowPrecisionUv1" ) );
			var edited = SlangMaterialCompiler.ShaderFingerprint( sources, name );
			Assert.AreNotEqual( fingerprint, edited, "a header edit that changes what it reads moves it" );

			// A header found in front of the one it read, in the first root
			(name, fingerprint) = SlangMaterialCompiler.ShaderDependency( module, roots, features, out sources );
			Directory.CreateDirectory( Path.Combine( first, "shaders", "lib" ) );
			File.WriteAllText( Path.Combine( first, "shaders", "lib", "inputs.slangh" ), Header( "Uv" ) );
			Assert.AreNotEqual( fingerprint, SlangMaterialCompiler.ShaderFingerprint( sources, name ), "a header in front of it moves it" );
		}
		finally
		{
			SlangMaterialCompiler.SourcesCheckMs = check;
			Directory.Delete( folder, true );
		}
	}
}
