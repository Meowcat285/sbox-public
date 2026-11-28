using NativeEngine;

namespace Sandbox.Engine.Shaders;

/// <summary>
/// A VFX shader being compiled or recompiled: the native compile's own object, which nothing draws with and no material
/// names. <see cref="Shader"/> is the resource; this is only the compile's working state, freed when the compile is done.
/// </summary>
internal sealed class VfxShader : IDisposable
{
	internal CVfx native;

	const int VFX_CHECK_MD5_AGAINST_SOURCE = (1 << 0);
	const int VFX_COMPUTE_MD5_CHECKSUMS = (1 << 4);
	const int VFX_ALLOW_OTHER_ABI = (1 << 5);

	internal VfxShader()
	{
		native = CVfx.Create();
	}

	~VfxShader() => Dispose();

	public void Dispose()
	{
		if ( native.IsNull ) return;

		var n = native;
		native = default;
		n.Delete();
		GC.SuppressFinalize( this );
	}

	/// <summary>
	/// Loads from the compiled resource, unless it's out of date by comparing the md5, in which case it returns false
	/// </summary>
	internal bool LoadFromCompiledUnlessOutOfDate( string filename )
	{
		return native.CreateFromResourceFile( filename, VfxCompileTarget_t.SM_6_0_VULKAN, VFX_CHECK_MD5_AGAINST_SOURCE, true );
	}

	/// <summary>
	/// Loads the shader from an already-compiled <c>.shader_c</c> so it can be recompiled, WITHOUT loading the per-static-combo compiled data.
	/// Programs from an older ABI epoch load too, since bringing them up to date is the point.
	/// </summary>
	internal bool LoadCompiledForRecompile( string filename )
	{
		return native.CreateFromResourceFile( filename, VfxCompileTarget_t.SM_6_0_VULKAN, VFX_ALLOW_OTHER_ABI, true );
	}

	/// <summary>
	/// Loads all shader programs from the shader source file
	/// </summary>
	internal bool LoadFromSource( string filename )
	{
		return native.CreateFromShaderFile( filename, VfxCompileTarget_t.SM_6_0_VULKAN, VFX_COMPUTE_MD5_CHECKSUMS );
	}

	internal ShaderProgram GetProgram( ShaderProgramType program ) => new( this, program );

	internal bool HasProgram( ShaderProgramType program ) => native.HasShaderProgram( program );
}
