using System;
using Borealis.Source2.Shaders;

namespace BorealisTests;

/// <summary>
/// The shaders Borealis.Gpu's renderer keeps by the path materials name them with (<see cref="ShadersByPath"/>), as a
/// material resolves its shader before and after its file is dropped into a folder: a path not found is forgotten once a
/// shader file is written, and a material that kept the miss resolves again; one found is kept.
/// </summary>
[TestClass]
public class ShadersByPathTests
{
	/// <summary>A material's shader as BorealisGpuRenderBackend.ShaderOf resolves it: by version, then by path, then loaded.</summary>
	sealed class Material
	{
		public ShaderFile Shader;
		public int Loaded = -1;
		public int Loads;

		public ShaderFile Resolve( ShadersByPath shaders, long generation, string path, Func<ShaderFile> load )
		{
			shaders.Observe( generation );
			if ( Loaded == shaders.Version ) return Shader;
			if ( !shaders.TryGet( path, out var shader ) )
			{
				Loads++;
				shader = load();
				shaders.Set( path, shader );
			}

			(Shader, Loaded) = (shader, shaders.Version);
			return shader;
		}
	}

	[TestMethod]
	public void AMaterialsMissIsResolvedAgainOnceAShaderFileIsWritten()
	{
		// Any shader will do: what is cached by path is the object, so it needs no compiled file
		var unlit = ShaderFile.FromModule( "shaders/dropped.shader", [], [], [] );
		var shaders = new ShadersByPath();
		var material = new Material();
		var other = new Material();
		ShaderFile onDisk = null;

		Assert.IsNull( material.Resolve( shaders, 0, "shaders/dropped.shader", () => onDisk ) );
		Assert.IsNull( material.Resolve( shaders, 0, "shaders/dropped.shader", () => onDisk ) );
		Assert.IsNull( other.Resolve( shaders, 0, "shaders/dropped.shader", () => onDisk ) );
		Assert.AreEqual( 1, material.Loads + other.Loads, "the miss is kept while nothing is written" );

		// The shader is dropped into a mounted folder and its file told written
		onDisk = unlit;
		Assert.AreSame( unlit, material.Resolve( shaders, 1, "shaders/dropped.shader", () => onDisk ), "the same material resolves again" );
		Assert.AreSame( unlit, other.Resolve( shaders, 1, "shaders/dropped.shader", () => onDisk ), "another of the path finds it kept" );
		Assert.AreEqual( 2, material.Loads + other.Loads );

		// Found shaders are kept through later writes
		var version = shaders.Version;
		Assert.AreSame( unlit, material.Resolve( shaders, 2, "shaders/dropped.shader", () => null ) );
		Assert.AreEqual( version, shaders.Version, "nothing missing: nothing forgotten" );
		Assert.AreEqual( 2, material.Loads + other.Loads );
	}
}
