using Editor.TerrainEditor;
using Sandbox.Clutter;
using System;

namespace Editor;

/// <summary>
/// How the Clutter brush spreads what it paints over its circle.
/// </summary>
public class ClutterSpraySettings
{
	/// <summary>
	/// Share of the radius, from the edge in, over which the brush thins to nothing. 0 is a hard edge, 1 thins from the centre.
	/// </summary>
	[Property, Range( 0.0f, 1.0f ), Step( 0.01f ), WideMode] public float Falloff { get; set; } = 0f;

	/// <summary>
	/// Painting over clutter already there tops it up to the definition's density instead of adding more.
	/// </summary>
	[Property] public bool ConstantDensity { get; set; } = true;
}

[EditorTool( "clutter" )]
[Title( "Clutter" )]
[Icon( "forest" )]
public sealed class ClutterTool : EditorTool
{
	private BrushPreviewSceneObject _brushPreview;
	private ClutterList _clutterList;
	public BrushSettings BrushSettings { get; private set; } = new();
	public ClutterSpraySettings SpraySettings { get; private set; } = new();
	[Property] public ClutterDefinition SelectedClutter { get; set; }

	public ClutterTool()
	{
		RebuildSidebarOnSelectionChange = false;
	}

	private bool _erasing = false;
	private bool _dragging = false;
	private bool _painting = false;
	private Vector3 _lastPaintPosition;
	private float _paintDistanceThreshold => BrushSettings.Size * 0.5f;

	public override Widget CreateToolSidebar()
	{
		var sidebar = new ToolSidebarWidget();
		sidebar.AddTitle( "Clutter Brush Settings", "brush" );
		sidebar.MinimumWidth = 300;

		// Brush Properties
		{
			var group = sidebar.AddGroup( "Brush Properties" );
			var so = BrushSettings.GetSerialized();
			group.Add( ControlSheet.CreateRow( so.GetProperty( nameof( BrushSettings.Size ) ) ) );
			group.Add( ControlSheet.CreateRow( so.GetProperty( nameof( BrushSettings.Opacity ) ) ) );
			var spray = SpraySettings.GetSerialized();
			group.Add( ControlSheet.CreateRow( spray.GetProperty( nameof( ClutterSpraySettings.Falloff ) ) ) );
			group.Add( ControlSheet.CreateRow( spray.GetProperty( nameof( ClutterSpraySettings.ConstantDensity ) ) ) );
		}

		// Clutter Selection
		{
			var group = sidebar.AddGroup( "Clutter Definitions", SizeMode.Flexible );
			_clutterList = new ClutterList( sidebar );
			_clutterList.MinimumHeight = 300;
			_clutterList.OnClutterSelected = ( clutter ) =>
			{
				SelectedClutter = clutter;
			};

			SelectedClutter = _clutterList.SelectedClutter;
			group.Add( _clutterList );
		}

		// Clear All
		{
			var group = sidebar.AddGroup( "Actions" );
			var clearBtn = new Button( "Clear All", "delete_sweep" );
			clearBtn.Clicked += () =>
			{
				var system = Scene.GetSystem<ClutterGridSystem>();
				system?.ClearAllPainted();
			};
			clearBtn.ToolTip = "Remove all painted clutter";
			group.Add( clearBtn );

			var reprojectBtn = new Button( "Reproject", "vertical_align_bottom" );
			reprojectBtn.Clicked += () =>
			{
				var system = Scene.GetSystem<ClutterGridSystem>();
				if ( system is null ) return;
				var result = ClutterSpray.Reproject( system );
				Log.Info( $"Clutter reprojected: {result.Moved} moved, {result.Removed} removed, {result.Kept} unchanged" );
			};
			reprojectBtn.ToolTip = "Put painted clutter back on the geometry under it, after that geometry moved or changed. Clutter with no surface within 1024 units is removed";
			group.Add( reprojectBtn );
		}

		return sidebar;
	}

	public override void OnUpdate()
	{
		var ctlrHeld = Gizmo.IsCtrlPressed;
		if ( Gizmo.IsCtrlPressed && !_erasing )
		{
			_erasing = true;
		}

		DrawBrushPreview();

		Gizmo.Hitbox.BBox( BBox.FromPositionAndSize( Vector3.Zero, 999999 ) );

		if ( Gizmo.IsLeftMouseDown )
		{
			if ( !_dragging )
			{
				_dragging = true;
				OnPaintBegin();
			}

			OnPaintUpdate();
		}
		else if ( _dragging )
		{
			_dragging = false;
			OnPaintEnded();
		}

		if ( !ctlrHeld )
		{
			_erasing = false;
		}
	}

	public override void OnDisabled()
	{
		_brushPreview?.Delete();
	}

	private void OnPaintBegin()
	{
		_lastPaintPosition = Vector3.Zero;
	}

	private void OnPaintUpdate()
	{
		if ( SelectedClutter?.Scatterer == null ) return;

		var tr = Scene.Trace.Ray( Gizmo.CurrentRay, 100000 )
			.UseRenderMeshes( true )
			.WithTag( "solid" )
			.WithoutTags( "clutter" )
			.Run();

		if ( !tr.Hit ) return;
		if ( _lastPaintPosition != Vector3.Zero &&
			Vector3.DistanceBetween( tr.HitPosition, _lastPaintPosition ) < _paintDistanceThreshold )
			return;

		_lastPaintPosition = tr.HitPosition;

		var system = Scene.GetSystem<ClutterGridSystem>();
		var brushRadius = (float)BrushSettings.Size;

		if ( _erasing )
		{
			system.Erase( tr.HitPosition, brushRadius );
		}
		else
		{
			var stamp = new ClutterStamp( tr.HitPosition, brushRadius, BrushSettings.Opacity, SpraySettings.Falloff, SpraySettings.ConstantDensity, tr.Normal );
			ClutterSpray.Paint( system, SelectedClutter, stamp, Random.Shared.Next() );
		}

		_painting = true;
	}

	private void OnPaintEnded()
	{
		_lastPaintPosition = Vector3.Zero;

		if ( _painting )
		{
			var system = Scene.GetSystem<ClutterGridSystem>();
			system.Flush();
		}

		_painting = false;
	}

	private void DrawBrushPreview()
	{
		var tr = Scene.Trace.Ray( Gizmo.CurrentRay, 50000 )
			.UseRenderMeshes( true )
			.WithTag( "solid" )
			.WithoutTags( "clutter" )
			.Run();

		if ( !tr.Hit )
			return;

		_brushPreview ??= new BrushPreviewSceneObject( Gizmo.World );

		var brushRadius = BrushSettings.Size;
		var color = _erasing ? Color.FromBytes( 250, 150, 150 ) : Color.FromBytes( 150, 150, 250 );
		color.a = BrushSettings.Opacity;

		var brush = TerrainEditorTool.Brush;
		var previewPosition = tr.HitPosition + tr.Normal * 1f;
		var surfaceRotation = Rotation.LookAt( tr.Normal );

		_brushPreview.RenderLayer = SceneRenderLayer.OverlayWithDepth;
		_brushPreview.Bounds = BBox.FromPositionAndSize( 0, float.MaxValue );
		_brushPreview.Transform = new Transform( previewPosition, surfaceRotation );
		_brushPreview.Radius = brushRadius;
		_brushPreview.Texture = brush?.Texture;
		_brushPreview.Color = color;

		// Where the falloff starts
		var falloff = SpraySettings.Falloff;
		if ( !_erasing && falloff > 0f && falloff < 1f )
		{
			using ( Gizmo.Scope( "clutter_falloff", new Transform( previewPosition, surfaceRotation ) ) )
			{
				Gizmo.Draw.Color = Color.White.WithAlpha( 0.4f );
				Gizmo.Draw.LineCircle( Vector3.Zero, Vector3.Forward, brushRadius * (1f - falloff), sections: 48 );
			}
		}
	}
}
