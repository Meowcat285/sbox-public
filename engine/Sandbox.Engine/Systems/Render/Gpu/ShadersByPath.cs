using Borealis.Source2.Shaders;

namespace Sandbox;

/// <summary>
/// The shaders <see cref="BorealisGpuRenderBackend"/> loaded, by the path materials name them with, and a version that moves
/// whenever what's kept here is forgotten (a material keeps the shader it resolved to with the version it resolved in). A path
/// not found, or found where a mount may change what it finds (<see cref="ShaderLibrary.Load(string, out bool)"/>), is kept
/// with the files' version (<see cref="Borealis.Source2.ContentFiles.Version"/>) and the shader files' generation
/// (<see cref="ShaderLibrary.FilesGeneration"/>): once either moves, those are forgotten (and the version moves), so materials
/// of them look again. One found in a root is kept (a mount can't shadow it; a rewritten one comes back through
/// <see cref="Clear"/>, as a shader compiled while running). Render thread only.
/// </summary>
internal sealed class ShadersByPath
{
	readonly Dictionary<string, (ShaderFile Shader, bool MountDependent)> shaders = new( StringComparer.OrdinalIgnoreCase );
	long generation;
	(int, long) files;
	bool anyDependent;

	/// <summary>Moves whenever what's kept is forgotten: what was resolved in an older version is resolved again.</summary>
	public int Version { get; private set; }

	/// <summary>
	/// The files' version and shader files' generation now: if either moved since a path was kept as not found or
	/// mount-dependent, those are forgotten. Once per lookup; nothing is done or allocated while neither has moved.
	/// </summary>
	public void Observe( (int, long) filesVersion, long filesGeneration )
	{
		if ( filesGeneration == generation && filesVersion == files ) return;
		(generation, files) = (filesGeneration, filesVersion);
		if ( !anyDependent ) return;
		foreach ( var (path, kept) in shaders )
		{
			if ( kept.Shader is null || kept.MountDependent ) shaders.Remove( path );
		}

		anyDependent = false;
		Version++;
	}

	/// <summary>The shader kept for <paramref name="path"/>; true with null for one not found.</summary>
	public bool TryGet( string path, out ShaderFile shader )
	{
		var found = shaders.TryGetValue( path, out var kept );
		shader = kept.Shader;
		return found;
	}

	/// <summary>Keep what <paramref name="path"/> loaded, null for nothing; <paramref name="mountDependent"/> for one a mount may change.</summary>
	public void Set( string path, ShaderFile shader, bool mountDependent )
	{
		shaders[path] = (shader, mountDependent);
		anyDependent |= shader is null || mountDependent;
	}

	/// <summary>Forget everything (a shader compiled while running replaced one).</summary>
	public void Clear()
	{
		shaders.Clear();
		anyDependent = false;
		Version++;
	}
}
