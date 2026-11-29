using Borealis.Source2.Shaders;

namespace Sandbox;

/// <summary>
/// The shaders <see cref="BorealisGpuRenderBackend"/> loaded, by the path materials name them with, and a version that moves
/// whenever what's kept here is forgotten (a material keeps the shader it resolved to with the version it resolved in). A path
/// not found is kept with the shader files' generation (<see cref="ShaderLibrary.FilesGeneration"/>): once a shader file is
/// written, what wasn't found is forgotten (and the version moves), so materials of it look again. Render thread only.
/// </summary>
internal sealed class ShadersByPath
{
	readonly Dictionary<string, ShaderFile> shaders = new( StringComparer.OrdinalIgnoreCase );
	long generation;
	bool anyMissing;

	/// <summary>Moves whenever what's kept is forgotten: what was resolved in an older version is resolved again.</summary>
	public int Version { get; private set; }

	/// <summary>
	/// The shader files' generation now: if it moved since a path was kept as not found, those are forgotten. Once per
	/// lookup; nothing is done or allocated while it hasn't moved.
	/// </summary>
	public void Observe( long filesGeneration )
	{
		if ( filesGeneration == generation ) return;
		generation = filesGeneration;
		if ( !anyMissing ) return;
		foreach ( var (path, shader) in shaders )
		{
			if ( shader is null ) shaders.Remove( path );
		}

		anyMissing = false;
		Version++;
	}

	/// <summary>The shader kept for <paramref name="path"/>; true with null for one not found.</summary>
	public bool TryGet( string path, out ShaderFile shader ) => shaders.TryGetValue( path, out shader );

	/// <summary>Keep what <paramref name="path"/> loaded, null for nothing.</summary>
	public void Set( string path, ShaderFile shader )
	{
		shaders[path] = shader;
		anyMissing |= shader is null;
	}

	/// <summary>Forget everything (a shader compiled while running replaced one).</summary>
	public void Clear()
	{
		shaders.Clear();
		anyMissing = false;
		Version++;
	}
}
