using Editor;
using System;
using System.IO;

namespace EngineTests;

/// <summary>
/// The editor's shader upgrade (<see cref="ShaderUpgrade.UpgradeAsync"/>) with its real compile: VFX shaders the engine's
/// tests draw (Borealis.Gpu.Test's fixtures) upgrade to a standalone module that compiles, a geometry stage is dropped with a
/// note, and one whose Slang doesn't compile is left as it was.
/// </summary>
[TestClass]
public class ShaderUpgradeCompileTests
{
	const string Vfx = """
		HEADER
		{
			Description = "A project's VFX shader";
		}

		MODES
		{
			Forward();
		}

		COMMON
		{
			#include "common/shared.hlsl"
		}

		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
		};

		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};

		VS
		{
			#include "common/vertex.hlsl"

			PixelInput MainVs( VertexInput i )
			{
				PixelInput o = ProcessVertex( i );
				return FinalizeVertex( o );
			}
		}

		PS
		{
			#include "common/pixel.hlsl"

			float4 MainPs( PixelInput i ) : SV_Target0
			{
				return float4( i.vVertexColor.rgb, 1 );
			}
		}
		""";

	static string Fixture( string name ) => Path.Combine( AppContext.BaseDirectory, "Data", "ShaderUpgrade", name );

	static async Task<ShaderUpgrade.UpgradeResult> Upgrade( string name, string text )
	{
		var folder = Directory.CreateTempSubdirectory( "shaderupgrade" ).FullName;
		try
		{
			var shader = Path.Combine( folder, name );
			File.WriteAllText( shader, text );
			var result = await ShaderUpgrade.UpgradeAsync( shader );
			Console.WriteLine( $"{name}: {result.Kind}: {result.Message}" );

			var legacy = ShaderUpgrade.LegacyPath( shader );
			if ( result.Kind == ShaderUpgrade.UpgradeKind.Failed )
			{
				Assert.AreEqual( text, File.ReadAllText( shader ), $"{name}: the VFX source is back" );
				Assert.IsFalse( File.Exists( legacy ), $"{name}: no kept source is left" );
			}
			else
			{
				Assert.AreEqual( text, File.ReadAllText( legacy ), $"{name}: the original is kept" );
				Assert.IsFalse( ShaderUpgrade.IsLegacy( shader ), $"{name}: the .shader is Slang" );
			}

			return result;
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	[DataRow( "unlit.shader" )]
	[DataRow( "line.shader" )]
	[DataRow( "simple.shader" )]
	public async Task FixtureUpgradesAndCompiles( string name )
	{
		var result = await Upgrade( name, File.ReadAllText( Fixture( name ) ) );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.Upgraded, result.Kind, $"{result.Message}\n{result.Errors}" );
	}

	[TestMethod]
	public async Task ProjectShaderUpgradesAndCompiles()
	{
		var result = await Upgrade( "plain.shader", Vfx );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.Upgraded, result.Kind, $"{result.Message}\n{result.Errors}" );
	}

	[TestMethod]
	public async Task GeometryStageIsDroppedWithANoteAndCompiles()
	{
		var text = Vfx.ReplaceLineEndings( "\n" ).Replace( "PS\n{", "GS\n{\n\t[maxvertexcount( 3 )] void MainGs( triangle in PixelInput v[3], inout TriangleStream<PixelInput> s ) { }\n}\n\nPS\n{" );
		var result = await Upgrade( "outline.shader", text );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.UpgradedWithNotes, result.Kind, $"{result.Message}\n{result.Errors}" );
		Assert.AreEqual( 1, result.Notes.Count );
		StringAssert.Contains( result.Notes[0], "geometry stage" );
	}

	[TestMethod]
	public async Task ShaderThatDoesntCompileIsLeftAsItWas()
	{
		var text = Vfx.Replace( "return float4( i.vVertexColor.rgb, 1 );", "return g_vNotDeclaredAnywhere;" );
		var result = await Upgrade( "broken.shader", text );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.Failed, result.Kind );
		Assert.IsNotNull( result.Errors );
		StringAssert.Contains( result.Message, "doesn't compile" );
	}
}
