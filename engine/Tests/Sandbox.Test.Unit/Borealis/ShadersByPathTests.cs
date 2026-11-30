using System;
using Borealis.Source2.Shaders;

namespace BorealisTests;

/// <summary>
/// The shaders Borealis.Gpu's renderer keeps by the path materials name them with (<see cref="ShadersByPath"/>), as a
/// material resolves its shader before and after its file is dropped into a folder: a path not found is forgotten once a
/// shader file is written or a mount changes, and a material that kept the miss resolves again; one found in a root is kept,
/// one found where a mount may change it is looked for again.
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

		public ShaderFile Resolve( ShadersByPath shaders, long generation, string path, Func<ShaderFile> load, long mounts = 0, bool mountDependent = false )
		{
			shaders.Observe( (0, mounts), generation );
			if ( Loaded == shaders.Version ) return Shader;
			if ( !shaders.TryGet( path, out var shader ) )
			{
				Loads++;
				shader = load();
				shaders.Set( path, shader, mountDependent );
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

	/// <summary>
	/// A path not found is looked for again once a package mounts, with no shader file written: the package may have it.
	/// </summary>
	[TestMethod]
	public void AMaterialsMissIsResolvedAgainOnceAPackageMounts()
	{
		var packaged = ShaderFile.FromModule( "shaders/packaged.shader", [], [], [] );
		var shaders = new ShadersByPath();
		var material = new Material();
		ShaderFile available = null;

		Assert.IsNull( material.Resolve( shaders, 0, "shaders/packaged.shader", () => available, mounts: 1 ) );
		Assert.IsNull( material.Resolve( shaders, 0, "shaders/packaged.shader", () => available, mounts: 1 ) );
		Assert.AreEqual( 1, material.Loads, "the miss is kept while nothing mounts" );

		// The package mounts: the files' version moves, nothing is written
		available = packaged;
		Assert.AreSame( packaged, material.Resolve( shaders, 0, "shaders/packaged.shader", () => available, mounts: 2, mountDependent: true ), "the same material resolves again" );
		Assert.AreEqual( 2, material.Loads );
	}

	/// <summary>
	/// A shader found in a mount (or where one may shadow it) is looked for again once the mounts change or a shader file is
	/// written, so a package mounted later, or one unmounted, changes what its materials draw; one found in a root is kept.
	/// </summary>
	[TestMethod]
	public void AMountedHitIsResolvedAgainWhenTheMountsChange()
	{
		var mounted = ShaderFile.FromModule( "shaders/mounted.shader", [], [], [] );
		var replaced = ShaderFile.FromModule( "shaders/mounted.shader", [], [], [] );
		var engine = ShaderFile.FromModule( "shaders/engine.shader", [], [], [] );
		var shaders = new ShadersByPath();
		var material = new Material();
		var root = new Material();
		var onDisk = mounted;

		Assert.AreSame( mounted, material.Resolve( shaders, 0, "shaders/mounted.shader", () => onDisk, mounts: 1, mountDependent: true ) );
		Assert.AreSame( engine, root.Resolve( shaders, 0, "shaders/engine.shader", () => engine, mounts: 1 ) );
		Assert.AreSame( mounted, material.Resolve( shaders, 0, "shaders/mounted.shader", () => onDisk, mounts: 1, mountDependent: true ) );
		Assert.AreEqual( 1, material.Loads, "kept while the mounts stay" );

		// Another package mounts over it: the mounted hit is looked for again, the root's isn't
		onDisk = replaced;
		Assert.AreSame( replaced, material.Resolve( shaders, 0, "shaders/mounted.shader", () => onDisk, mounts: 2, mountDependent: true ) );
		Assert.AreSame( engine, root.Resolve( shaders, 0, "shaders/engine.shader", () => null, mounts: 2 ) );
		Assert.AreEqual( 2, material.Loads );
		Assert.AreEqual( 1, root.Loads, "a root's shader isn't shadowed by a mount" );

		// A shader file written in the mount: looked for again too
		Assert.AreSame( replaced, material.Resolve( shaders, 1, "shaders/mounted.shader", () => onDisk, mounts: 2, mountDependent: true ) );
		Assert.AreEqual( 3, material.Loads );
		Assert.AreEqual( 1, root.Loads );
	}
}
