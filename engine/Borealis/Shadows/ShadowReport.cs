namespace Borealis.Shadows;

/// <summary>
/// Why a light has no shadow map, for the editor's inspector (<see cref="ShadowReport"/>).
/// </summary>
internal enum ShadowDenial : byte
{
	/// <summary>It has one, or nothing said otherwise.</summary>
	None,

	/// <summary>The light casts none.</summary>
	Off,

	/// <summary>Baked without mixed shadows: its lightmap holds them.</summary>
	Baked,

	/// <summary>The quality settings turn this kind of shadow off (<see cref="ShadowSettings.LocalEnabled"/>, <see cref="ShadowSettings.CascadesEnabled"/>).</summary>
	QualityOff,

	/// <summary>Smaller on screen than <see cref="ShadowSettings.SizeCullThreshold"/>.</summary>
	TooSmall,

	/// <summary><see cref="ShadowSettings.MaxShadows"/> lights in the view had theirs first: the smallest on screen lose theirs.</summary>
	Budget,

	/// <summary>The view's shadow records are full: 512 spot lights and extra suns, 256 point lights, 8 extra suns.</summary>
	Full,

	/// <summary>New, and this frame's update budget is spent: drawn in a frame or two (<see cref="ShadowCache.HasRoomFor"/>).</summary>
	Waiting,
}

/// <summary>
/// What a light's shadow came to in the last frame a view lit with it, for the editor's inspector: its map's resolution, how
/// many maps (a sun's cascades), or why it has none. Views without shadows (reflections, skyboxes) don't say.
/// </summary>
internal struct ShadowReport
{
	/// <summary>The host frame it's from (<see cref="RenderHost.FrameCount"/>); 0 for never.</summary>
	public ulong Frame;

	/// <summary>Its map's resolution, or 0 for none.</summary>
	public int Resolution;

	/// <summary>How many maps of <see cref="Resolution"/>: a sun's cascades, 6 for a point light's cube, else 1.</summary>
	public int Maps;

	/// <summary>Why it has none, when <see cref="Resolution"/> is 0.</summary>
	public ShadowDenial Denied;

	/// <summary>
	/// Note what one view of <paramref name="frame"/> gave it. Within a frame a map beats having none, and a bigger map a
	/// smaller: the light's best view says.
	/// </summary>
	public void Note( ulong frame, int resolution, int maps, ShadowDenial denied )
	{
		if ( Frame == frame && resolution < Resolution ) return;
		if ( Frame == frame && resolution == Resolution && maps <= Maps && resolution > 0 ) return;
		(Frame, Resolution, Maps, Denied) = (frame, resolution, maps, resolution > 0 ? ShadowDenial.None : denied);
	}
}
