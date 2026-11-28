using System;
namespace Editor.MapCheck;

/// <summary>
/// What a map check found. The order is the order the problems list sorts them in.
/// </summary>
internal enum MapProblemKind
{
	NoSpawnPoint,
	MissingComponent,
	MissingPrefab,
	ObjectError,
	BrokenReference,
	SavedBrokenReference,
	ActionGraphError,
	MissingResource,
	MissingMeshMaterial,
	DuplicateSavedId,
	BadTransform,
	DuplicateObject,
	OverlappingSpawnPoints,
	MultipleMainCameras,
	RigidbodyWithoutCollider,
	EmptyMesh,
	OffGrid,
	FarFromOrigin,
	EmptyObject,
}

internal enum MapProblemSeverity
{
	Error,
	Warning,
	Info,
}

/// <summary>
/// One problem a map check found: what it is, which object (and component) it's on, and how to fix it if a fix is obvious.
/// </summary>
internal sealed class MapProblem
{
	public MapProblemKind Kind { get; init; }
	public string Message { get; init; }

	/// <summary>
	/// The object the problem is on. Null for scene-wide problems (no spawn point).
	/// </summary>
	public GameObject GameObject { get; init; }

	/// <summary>
	/// The component the problem is on, when it's one component's.
	/// </summary>
	public Component Component { get; init; }

	/// <summary>
	/// The fix, or null when there's no obvious one. Runs inside an undo scope the caller opens over <see cref="Changes"/>.
	/// </summary>
	public Action Fix { get; init; }

	/// <summary>
	/// What the fix does, in a few words ("Remove", "Snap to grid").
	/// </summary>
	public string FixLabel { get; init; }

	/// <summary>
	/// What the fix changes, so the caller can record it for undo.
	/// </summary>
	public MapFixChanges Changes { get; init; }

	public MapProblemSeverity Severity => MapChecks.SeverityOf( Kind );
	public string Title => MapChecks.TitleOf( Kind );
	public string Description => MapChecks.DescriptionOf( Kind );
	public bool CanFix => Fix is not null;

	public override string ToString() => GameObject is null ? $"{Title}: {Message}" : $"{Title}: {GameObject.Name}: {Message}";
}

/// <summary>
/// The objects and components a fix touches.
/// </summary>
internal sealed class MapFixChanges
{
	public List<GameObject> ChangedObjects { get; } = new();
	public List<Component> ChangedComponents { get; } = new();
	public List<Component> DestroyedComponents { get; } = new();
	public List<GameObject> DestroyedObjects { get; } = new();

	public static MapFixChanges ChangeObject( GameObject go ) { var c = new MapFixChanges(); c.ChangedObjects.Add( go ); return c; }
	public static MapFixChanges ChangeComponent( Component component ) { var c = new MapFixChanges(); c.ChangedComponents.Add( component ); return c; }
	public static MapFixChanges DestroyComponent( Component component ) { var c = new MapFixChanges(); c.DestroyedComponents.Add( component ); return c; }
	public static MapFixChanges DestroyObject( GameObject go ) { var c = new MapFixChanges(); c.DestroyedObjects.Add( go ); return c; }
}
