namespace Sandbox;

/// <summary>
/// The scene editor's cordons, saved with the scene. While the cordon is on, an editor scene draws only what touches one
/// of its enabled boxes (a <see cref="SceneCullingBox"/> that culls outside, per box), its gizmos show only for objects
/// placed inside one, and the viewport doesn't pick what it hides. With <see cref="CordonData.Compile"/> the scene compile
/// leaves out what's outside too. Game scenes ignore cordons.
/// </summary>
[Expose]
internal sealed class CordonSystem : GameObjectSystem<CordonSystem>
{
	CordonData _data = new();
	readonly List<SceneCullingBox> _culling = new();

	/// <summary>
	/// The cordon boxes and switches. Setting it applies it.
	/// </summary>
	[Property, Hide]
	public CordonData Data
	{
		get => _data;
		set
		{
			_data = value ?? new();
			Apply();
		}
	}

	public CordonSystem( Scene scene ) : base( scene )
	{
	}

	/// <summary>
	/// Whether the cordon limits what's drawn: it's on and has at least one enabled box.
	/// </summary>
	public bool IsActive => _data.Active && _data.Boxes is { } boxes && boxes.Exists( x => x.Enabled );

	/// <summary>
	/// Make the scene world's culling boxes match <see cref="Data"/>. Call after changing it in place.
	/// </summary>
	public void Apply()
	{
		foreach ( var box in _culling ) box.Delete();
		_culling.Clear();

		if ( Scene is not { IsEditor: true } || !IsActive || Scene.SceneWorld is not { } world || !world.IsValid() ) return;

		foreach ( var box in _data.Boxes )
		{
			if ( !box.Enabled ) continue;
			var bounds = box.Bounds;
			_culling.Add( new SceneCullingBox( world, new Transform( bounds.Center ), bounds.Size, SceneCullingBox.CullMode.Outside ) );
		}
	}

	/// <summary>
	/// Whether the cordon is active and <paramref name="bounds"/> touch none of its enabled boxes.
	/// </summary>
	public bool Hides( BBox bounds )
	{
		if ( !IsActive ) return false;
		foreach ( var box in _data.Boxes )
			if ( box.Enabled && box.Bounds.Overlaps( bounds ) ) return false;
		return true;
	}

	/// <summary>
	/// Whether the cordon is active and <paramref name="point"/> is inside none of its enabled boxes.
	/// </summary>
	public bool Hides( Vector3 point )
	{
		if ( !IsActive ) return false;
		foreach ( var box in _data.Boxes )
			if ( box.Enabled && box.Bounds.Contains( point ) ) return false;
		return true;
	}

	/// <summary>
	/// Whether an editor scene's active cordon hides <paramref name="go"/>: its bounds touch no enabled box.
	/// </summary>
	public static bool HidesObject( GameObject go )
	{
		if ( go?.Scene is not { IsEditor: true } scene || go is Scene ) return false;
		return scene.GetSystem<CordonSystem>() is { IsActive: true } cordon && cordon.Hides( go.GetBounds() );
	}

	public override void Dispose()
	{
		foreach ( var box in _culling ) box.Delete();
		_culling.Clear();
		base.Dispose();
	}

	/// <summary>
	/// What a scene stores about its cordons.
	/// </summary>
	public sealed class CordonData
	{
		/// <summary>
		/// The cordon is on: the editor draws only what touches an enabled box.
		/// </summary>
		public bool Active { get; set; }

		/// <summary>
		/// While the cordon is on, the scene compile leaves out what's outside every enabled box.
		/// </summary>
		public bool Compile { get; set; }

		public List<CordonBox> Boxes { get; set; } = [];
	}

	/// <summary>
	/// One cordon box, axis aligned in world space.
	/// </summary>
	public sealed class CordonBox
	{
		public string Name { get; set; } = "Cordon";
		public BBox Bounds { get; set; }
		public bool Enabled { get; set; } = true;
	}
}
