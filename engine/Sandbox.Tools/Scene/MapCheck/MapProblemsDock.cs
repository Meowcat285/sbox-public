using System;
using Editor.MapCheck;

namespace Editor;

/// <summary>
/// Map Problems: runs <see cref="MapChecks"/> over the active scene and lists what they find, with the object each is on.
/// Clicking a problem selects its object, double-clicking frames it, and Fix (or Fix All) applies the obvious fix where
/// there is one, as one undo step. The list runs again whenever the scene changes.
/// </summary>
[Dock( "Editor", "Map Problems", "rule" )]
public sealed class MapProblemsDock : Widget
{
	enum Filter { All, Errors, Warnings, Info, Fixable }

	const float KindWidth = 150;
	const float ObjectWidth = 170;
	const float FixWidth = 90;

	SceneEditorSession _session;
	List<MapProblem> _problems = new();
	List<MapProblem> _shown = new();
	MapProblem _selected;
	Filter _filter;
	bool _dirty = true;

	readonly Label _counts;
	readonly Button _fixAll;
	readonly ProblemList _list;
	readonly Label _description;

	public MapProblemsDock( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();
		MinimumSize = new Vector2( 300, 120 );

		var bar = Layout.AddRow();
		bar.Margin = new Sandbox.UI.Margin( 4, 4 );
		bar.Spacing = 6;

		var run = bar.Add( new Button( "Check", "refresh", this ) { ToolTip = "Run the checks again" } );
		run.Clicked = () => _dirty = true;

		_counts = bar.Add( new Label( this ) { Color = Theme.TextControl }, 1 );

		var filter = bar.Add( new ComboBox( this ) { ToolTip = "Which problems to list", FixedWidth = 100 } );
		foreach ( var value in Enum.GetValues<Filter>() )
		{
			var v = value;
			filter.AddItem( value.ToString(), onSelected: () => { _filter = v; RefreshList(); }, selected: v == Filter.All );
		}

		_fixAll = bar.Add( new Button( "Fix All", "build", this ) { ToolTip = "Apply every listed fix, as one undo step" } );
		_fixAll.Clicked = () => ApplyFixes( _shown.Where( x => x.CanFix ).ToList(), "Fix All Map Problems" );

		var header = Layout.AddRow();
		header.Margin = new Sandbox.UI.Margin( 6, 0, 6, 2 );
		header.Add( new Label( "Problem", this ) { FixedWidth = KindWidth, Color = Theme.TextLight } );
		header.Add( new Label( "Object", this ) { FixedWidth = ObjectWidth, Color = Theme.TextLight } );
		header.Add( new Label( "Detail", this ) { Color = Theme.TextLight }, 1 );
		header.Add( new Label( "Fix", this ) { FixedWidth = FixWidth, Alignment = TextFlag.RightCenter, Color = Theme.TextLight } );

		_list = Layout.Add( new ProblemList( this ), 1 );
		_list.ItemSize = new Vector2( 0, Theme.RowHeight );
		_list.ItemSpacing = 0;
		_list.Margin = 0;
		_list.MultiSelect = false;
		_list.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.ControlBackground );
			Paint.DrawRect( _list.LocalRect );
			return false;
		};
		_list.ItemPaint = PaintItem;
		_list.ItemSelected = item => Select( item as MapProblem, frame: false );
		_list.ItemActivated = item => Select( item as MapProblem, frame: true );

		_description = Layout.Add( new Label( this ) { WordWrap = true, Color = Theme.TextControl, MinimumHeight = 40 } );
		_description.ContentMargins = new Sandbox.UI.Margin( 6, 4 );
	}

	static SceneEditorSession ActiveSession => SceneEditorSession.Active is { IsPlaying: false } session ? session : null;

	// Made once: passing the method itself would make a delegate each call
	Func<int> _sceneHash;

	int SceneHash()
	{
		var undo = _session?.UndoSystem;
		return HashCode.Combine( _session, _session?.Scene, undo?.Back.Count, undo?.Back.Count > 0 ? undo.Back.Peek() : null, undo?.Forward.Count, _session?.HasUnsavedChanges );
	}

	[EditorEvent.Frame]
	void Frame()
	{
		if ( !Visible ) return;

		var active = ActiveSession;
		if ( !ReferenceEquals( active, _session ) )
		{
			_session = active;
			_dirty = true;
		}

		// Run again once the scene stops changing for a moment: an edit, an undo, a save.
		if ( SetContentHash( _sceneHash ??= SceneHash, 0.3f ) ) _dirty = true;

		if ( _dirty ) Run();
	}

	void Run()
	{
		_dirty = false;
		_problems = _session?.Scene is { } scene ? MapChecks.Run( scene ) : new();
		if ( _selected is not null )
			_selected = _problems.FirstOrDefault( x => x.Kind == _selected.Kind && x.GameObject == _selected.GameObject && x.Message == _selected.Message );
		RefreshList();
	}

	void RefreshList()
	{
		_shown = _problems.Where( x => _filter switch
		{
			Filter.Errors => x.Severity == MapProblemSeverity.Error,
			Filter.Warnings => x.Severity == MapProblemSeverity.Warning,
			Filter.Info => x.Severity == MapProblemSeverity.Info,
			Filter.Fixable => x.CanFix,
			_ => true
		} ).ToList();

		var errors = _problems.Count( x => x.Severity == MapProblemSeverity.Error );
		var warnings = _problems.Count( x => x.Severity == MapProblemSeverity.Warning );
		var info = _problems.Count - errors - warnings;
		var fixable = _shown.Count( x => x.CanFix );
		_counts.Text = _session is null
			? "No scene open"
			: $"{Count( errors, "error" )}   {Count( warnings, "warning" )}   {info} info   {fixable} fixable";
		_fixAll.Enabled = fixable > 0;

		_list.SetItems( _shown.Cast<object>() );
		if ( _selected is not null && _shown.Contains( _selected ) ) _list.SelectItem( _selected, skipEvents: true );
		else _selected = null;
		UpdateDescription();
		_list.Update();
	}

	static string Count( int n, string what ) => n == 1 ? $"1 {what}" : $"{n} {what}s";

	void UpdateDescription()
	{
		_description.Text = _selected is null
			? (_session is null ? "" : _problems.Count == 0 ? "No problems found." : "Select a problem to see what it means. Double-click to frame its object.")
			: _selected.Description;
	}

	void Select( MapProblem problem, bool frame )
	{
		_selected = problem;
		UpdateDescription();
		if ( problem?.GameObject is not { } go || !go.IsValid() || _session is null ) return;

		_session.Selection.Set( go );
		if ( frame )
		{
			var bounds = go.GetBounds();
			_session.FrameTo( bounds.Size.Length > 1 ? bounds : BBox.FromPositionAndSize( go.WorldPosition, 64 ) );
		}
	}

	/// <summary>
	/// Apply fixes as one undo step, then check again.
	/// </summary>
	void ApplyFixes( List<MapProblem> fixes, string title )
	{
		if ( _session is null || fixes.Count == 0 ) return;

		MapChecks.ApplyFixes( _session, fixes, title );
		_dirty = true;
	}

	void PaintItem( VirtualWidget item )
	{
		if ( item.Object is not MapProblem problem ) return;

		var selected = item.Selected || item.Pressed;
		var row = item.Rect;
		row.Left = 0;
		row.Right = _list.Width;

		Paint.ClearPen();
		if ( selected ) { Paint.SetBrush( Theme.TextControl.WithAlpha( 0.16f ) ); Paint.DrawRect( row ); }
		else if ( item.Hovered ) { Paint.SetBrush( Theme.TextControl.WithAlpha( 0.07f ) ); Paint.DrawRect( row ); }
		else if ( item.Row % 2 == 0 ) { Paint.SetBrush( Theme.SurfaceLightBackground.WithAlpha( 0.1f ) ); Paint.DrawRect( row ); }

		var r = item.Rect.Shrink( 6, 0 );
		var kind = new Rect( r.Left, r.Top, KindWidth, r.Height );
		var obj = new Rect( kind.Right, r.Top, ObjectWidth, r.Height );
		var fix = FixRect( item.Rect );
		var detail = new Rect( obj.Right, r.Top, MathF.Max( 0, fix.Left - obj.Right - 6 ), r.Height );

		// Severity is a thin bar at the row's edge: red for errors, light grey for warnings, dark grey for info.
		Paint.SetBrush( problem.Severity switch
		{
			MapProblemSeverity.Error => Theme.Red.WithAlpha( 0.8f ),
			MapProblemSeverity.Warning => Theme.TextControl.WithAlpha( 0.7f ),
			_ => Theme.TextControl.WithAlpha( 0.25f )
		} );
		Paint.DrawRect( new Rect( 0, row.Top + 3, 3, row.Height - 6 ) );

		var alpha = selected ? 1.0f : 0.85f;
		Paint.SetPen( Theme.TextControl.WithAlpha( alpha ) );
		Paint.DrawText( kind, problem.Title, TextFlag.LeftCenter | TextFlag.SingleLine );
		Paint.DrawText( obj, problem.GameObject is { } go ? (go.IsValid() ? go.Name : "(deleted)") : "Scene", TextFlag.LeftCenter | TextFlag.SingleLine );
		Paint.SetPen( Theme.TextControl.WithAlpha( alpha * 0.75f ) );
		Paint.DrawText( detail, problem.Message, TextFlag.LeftCenter | TextFlag.SingleLine );

		if ( problem.CanFix )
		{
			var over = item.Hovered && fix.IsInside( _list.FromScreen( Application.CursorPosition ) );
			Paint.SetPen( Theme.TextControl.WithAlpha( over ? 1.0f : 0.6f ) );
			Paint.DrawText( fix, problem.FixLabel ?? "Fix", TextFlag.RightCenter | TextFlag.SingleLine );
		}
	}

	static Rect FixRect( Rect row )
	{
		var r = row.Shrink( 6, 0 );
		return new Rect( r.Right - FixWidth, r.Top, FixWidth, r.Height );
	}

	sealed class ProblemList : ListView
	{
		readonly MapProblemsDock _dock;

		public ProblemList( MapProblemsDock dock ) : base( dock )
		{
			_dock = dock;
		}

		protected override bool OnItemPressed( VirtualWidget pressedItem, MouseEvent e )
		{
			if ( pressedItem.Object is MapProblem { CanFix: true } problem && FixRect( pressedItem.Rect ).IsInside( e.LocalPosition ) )
			{
				_dock.ApplyFixes( [problem], $"Fix {problem.Title}" );
				return false;
			}

			return true;
		}
	}
}
