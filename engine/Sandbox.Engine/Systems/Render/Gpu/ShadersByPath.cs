using Borealis.Source2.Shaders;

namespace Sandbox;

/// <summary>
/// The shaders <see cref="BorealisGpuRenderBackend"/> loaded, by the path materials name them with, and a version that moves
/// whenever what's kept here is forgotten (a material keeps the shader it resolved to with the version it resolved in). A path
/// not found, or found where a mount may change what it finds (<see cref="ShaderLibrary.Load(string, out bool)"/>), is
/// forgotten once the files' version (<see cref="Borealis.Source2.ContentFiles.Version"/>) moves; everything is once the
/// shader files' generation (<see cref="ShaderLibrary.FilesGeneration"/>) does, so a rewritten root shader is asked for again
/// (the library hands back the same shader for a file that's unchanged). A miss that came of a mount that couldn't be read is
/// forgotten a moment later. What a path found before it was forgotten is told when it finds another
/// (<see cref="Set"/>), so the materials holding the old one take the new. Render thread only.
/// </summary>
internal sealed class ShadersByPath
{
	readonly Dictionary<string, (ShaderFile Shader, bool MountDependent)> shaders = new( StringComparer.OrdinalIgnoreCase );

	// What forgotten paths had found, until they're looked up again
	readonly Dictionary<string, ShaderFile> forgotten = new( StringComparer.OrdinalIgnoreCase );
	long generation;
	(int, long) files;
	bool anyDependent;

	// When a miss of a mount that couldn't be read is forgotten (Environment.TickCount64); MaxValue with none
	long retryAt = long.MaxValue;

	/// <summary>Moves whenever what's kept is forgotten: what was resolved in an older version is resolved again.</summary>
	public int Version { get; private set; }

	/// <summary>
	/// The files' version and shader files' generation now: if the version moved since a path was kept as not found or
	/// mount-dependent, those are forgotten; if the generation moved, everything is. Once per lookup; nothing is done or
	/// allocated while neither has moved.
	/// </summary>
	public void Observe( (int, long) filesVersion, long filesGeneration )
	{
		if ( retryAt != long.MaxValue && Environment.TickCount64 >= retryAt )
		{
			retryAt = long.MaxValue;
			Forget( dependentOnly: true, missesOnly: true );
		}

		if ( filesGeneration == generation && filesVersion == files ) return;
		var written = filesGeneration != generation;
		(generation, files) = (filesGeneration, filesVersion);
		if ( written ) Forget( dependentOnly: false, missesOnly: false );
		else if ( anyDependent ) Forget( dependentOnly: true, missesOnly: false );
	}

	void Forget( bool dependentOnly, bool missesOnly )
	{
		if ( shaders.Count == 0 ) return;
		foreach ( var (path, kept) in shaders )
		{
			if ( missesOnly ? kept.Shader is not null : dependentOnly && kept.Shader is not null && !kept.MountDependent ) continue;
			if ( kept.Shader is not null ) forgotten[path] = kept.Shader;
			shaders.Remove( path );
		}

		if ( !missesOnly ) anyDependent = false;
		Version++;
	}

	/// <summary>The shader kept for <paramref name="path"/>; true with null for one not found.</summary>
	public bool TryGet( string path, out ShaderFile shader )
	{
		var found = shaders.TryGetValue( path, out var kept );
		shader = kept.Shader;
		return found;
	}

	/// <summary>
	/// Keep what <paramref name="path"/> loaded, null for nothing; <paramref name="mountDependent"/> for one a mount may change,
	/// <paramref name="retry"/> for a miss of a mount that couldn't be read. The shader it found before it was forgotten when
	/// that's another (the materials holding it should take this one), else null.
	/// </summary>
	public ShaderFile Set( string path, ShaderFile shader, bool mountDependent, bool retry = false )
	{
		shaders[path] = (shader, mountDependent);
		anyDependent |= shader is null || mountDependent;
		if ( retry && shader is null ) retryAt = Math.Min( retryAt, Environment.TickCount64 + 1000 );
		if ( forgotten.Count == 0 || shader is null || !forgotten.Remove( path, out var before ) ) return null;
		return ReferenceEquals( before, shader ) ? null : before;
	}

	/// <summary>Forget everything (a shader compiled while running replaced one, and its materials took it).</summary>
	public void Clear()
	{
		shaders.Clear();
		forgotten.Clear();
		anyDependent = false;
		Version++;
	}
}
