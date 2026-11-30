using Borealis.Source2.Shaders;

namespace Sandbox;

/// <summary>
/// The shaders <see cref="BorealisGpuRenderBackend"/> loaded, by the path materials name them with, and a version that moves
/// whenever what's kept here is forgotten (a material keeps the shader it resolved to with the version it resolved in). A path
/// not found, or found where a mount may change what it finds (<see cref="ShaderLibrary.Load(string, out bool)"/>), is
/// forgotten once the files' version (<see cref="Borealis.Source2.ContentFiles.Version"/>) moves; everything is once the
/// shader files' generation (<see cref="ShaderLibrary.FilesGeneration"/>) does, so a rewritten root shader is asked for again
/// (the library hands back the same shader for a file that's unchanged). What came of a mount that couldn't be read (a miss,
/// or a lower place's file found in its stead) is forgotten a moment later.
/// <para>
/// What a path found before it was forgotten is told when it finds another (<see cref="Set"/>). The path keeps drawing the one
/// it had until the frame's handoff (<see cref="Defer"/>, <see cref="TakeDeferred"/>): then the materials of that path take the
/// new one and the path publishes it, together, never while draws record. Render thread only.
/// </para>
/// </summary>
internal sealed class ShadersByPath
{
	readonly Dictionary<string, (ShaderFile Shader, bool MountDependent, bool Retry)> shaders = new( StringComparer.OrdinalIgnoreCase );

	// What forgotten paths had found, until they're looked up again
	readonly Dictionary<string, ShaderFile> forgotten = new( StringComparer.OrdinalIgnoreCase );

	// Paths that found another shader, keeping the one they had until the frame's handoff
	readonly Dictionary<string, Replacement> deferred = new( StringComparer.OrdinalIgnoreCase );
	long generation;
	(int, long) files;
	bool anyDependent;

	// When what came of a mount that couldn't be read is forgotten (Environment.TickCount64); MaxValue with none
	long retryAt = long.MaxValue;

	/// <summary>A path's shader found again as another: the one its materials hold, and the one they take at the handoff.</summary>
	internal readonly record struct Replacement( string Path, ShaderFile Before, ShaderFile Now, bool MountDependent, bool Retry );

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
			Forget( dependentOnly: true, retriesOnly: true );
		}

		if ( filesGeneration == generation && filesVersion == files ) return;
		var written = filesGeneration != generation;
		(generation, files) = (filesGeneration, filesVersion);
		if ( written ) Forget( dependentOnly: false, retriesOnly: false );
		else if ( anyDependent ) Forget( dependentOnly: true, retriesOnly: false );
	}

	void Forget( bool dependentOnly, bool retriesOnly )
	{
		if ( shaders.Count == 0 ) return;
		foreach ( var (path, kept) in shaders )
		{
			if ( retriesOnly ? !kept.Retry : dependentOnly && kept.Shader is not null && !kept.MountDependent ) continue;
			if ( kept.Shader is not null ) forgotten[path] = kept.Shader;
			shaders.Remove( path );
		}

		if ( !retriesOnly ) anyDependent = false;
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
	/// <paramref name="retry"/> for what came of a mount that couldn't be read (forgotten a moment later). The shader it found
	/// before it was forgotten when that's another (the materials holding it should take this one), else null.
	/// </summary>
	public ShaderFile Set( string path, ShaderFile shader, bool mountDependent, bool retry = false )
	{
		shaders[path] = (shader, mountDependent, retry);
		anyDependent |= shader is null || mountDependent;
		if ( retry ) retryAt = Math.Min( retryAt, Environment.TickCount64 + 1000 );
		if ( forgotten.Count == 0 || shader is null || !forgotten.Remove( path, out var before ) ) return null;
		return ReferenceEquals( before, shader ) ? null : before;
	}

	/// <summary>
	/// <paramref name="path"/> found <paramref name="now"/> in place of <paramref name="before"/> (<see cref="Set"/>): it keeps
	/// <paramref name="before"/> until <see cref="TakeDeferred"/> hands the change over at the frame's handoff.
	/// </summary>
	public void Defer( string path, ShaderFile before, ShaderFile now, bool mountDependent, bool retry = false )
	{
		shaders[path] = (before, mountDependent, retry);
		deferred[path] = new Replacement( path, before, now, mountDependent, retry );
	}

	/// <summary>Whether any path waits for the handoff (<see cref="Defer"/>).</summary>
	public bool AnyDeferred => deferred.Count > 0;

	/// <summary>The paths waiting for the handoff, handed over once: the caller moves their materials, then <see cref="Publish"/>es each.</summary>
	public Replacement[] TakeDeferred()
	{
		if ( deferred.Count == 0 ) return [];
		var taken = deferred.Values.ToArray();
		deferred.Clear();
		return taken;
	}

	/// <summary>A deferred path's new shader, now that its materials hold it: what resolved to the old one resolves again.</summary>
	public void Publish( Replacement replacement )
	{
		// Forgotten meanwhile (a write, a mount): it's looked up again, and the one its materials now hold is what it had
		if ( !shaders.TryGetValue( replacement.Path, out var kept ) || !ReferenceEquals( kept.Shader, replacement.Before ) )
		{
			if ( forgotten.TryGetValue( replacement.Path, out var had ) && ReferenceEquals( had, replacement.Before ) ) forgotten[replacement.Path] = replacement.Now;
			return;
		}

		Set( replacement.Path, replacement.Now, replacement.MountDependent, replacement.Retry );
		Version++;
	}

	/// <summary>
	/// Forget every shader kept (a shader compiled while running replaced one): what each path had stays known, so a path
	/// whose shader is found again as another still moves its materials, but for the paths <paramref name="compiled"/> says
	/// (the compiled shader's, whose materials took it already).
	/// </summary>
	public void Clear( Func<string, bool> compiled = null )
	{
		foreach ( var (path, kept) in shaders )
		{
			if ( kept.Shader is not null ) forgotten[path] = kept.Shader;
		}

		shaders.Clear();
		if ( compiled is not null )
		{
			foreach ( var path in forgotten.Keys ) if ( compiled( path ) ) forgotten.Remove( path );
			foreach ( var path in deferred.Keys ) if ( compiled( path ) ) deferred.Remove( path );
		}

		anyDependent = false;
		Version++;
	}
}
