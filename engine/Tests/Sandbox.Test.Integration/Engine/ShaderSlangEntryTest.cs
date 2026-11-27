using Sandbox.Engine.Shaders;
using Sandbox.Tasks;
using System.IO;

namespace EngineTests;

/// <summary>
/// A Slang <c>.shader</c> (no top-level vfx blocks: Sandbox.ShaderCompiler.ShaderFormat) never reaches vfx: the compile every
/// vfx route goes through (the editor's, hotload, ShaderCompiler's <c>*</c>) says it's Slang and writes nothing, so its
/// <c>.shader_c</c> is only ever the Slang compile (SLGC).
/// </summary>
[TestClass]
public class ShaderSlangEntryTest
{
	[TestMethod]
	public void SlangShaderIsntCompiledByVfx()
	{
		var folder = EngineFileSystem.Root.GetFullPath( "/.source2/shadercache/compiled/tests" );
		Directory.CreateDirectory( folder );
		var path = Path.Combine( folder, "slang_entry_test.shader" );
		File.WriteAllText( path, "#include \"sbox/pass.slangh\"\nMode( Default );\n[shader( \"pixel\" )] float4 MainPs() : SV_Target0 { return 1; }\n" );

		try
		{
			var result = AsyncPump.RunSynchronously( () => ShaderCompile.Compile( path, "tests/slang_entry_test.shader", new ShaderCompileOptions { ForceRecompile = true, ConsoleOutput = false }, default ) );
			Assert.IsTrue( result.Slang, "told Slang by its content" );
			Assert.IsTrue( result.Success && result.Skipped );
			Assert.IsNull( result.CompiledShader );
			Assert.IsFalse( File.Exists( path + "_c" ), "vfx wrote nothing" );
		}
		finally
		{
			File.Delete( path );
			File.Delete( path + "_c" );
		}
	}
}
