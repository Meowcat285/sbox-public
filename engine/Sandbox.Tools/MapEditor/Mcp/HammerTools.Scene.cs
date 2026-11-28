using Editor.MapEditor;
using Editor.VmapImport;
using System.ComponentModel;

namespace Editor.Mcp;

internal static partial class HammerTools
{
	[McpTool( "hammer_convert_to_scene" )]
	[Description( "Convert a VMAP into a new .scene containing editable scene meshes. Local Hammer instances remain linked scene instances; external VMAP prefabs become .prefab assets beside the scene. Preserves the source map. Reports unsupported features. The output filename must not already exist." )]
	public static async Task<object> ConvertToScene(
		[Description( "Scene filename, absolute or relative to the current project's assets." )] string path,
		[Description( "VMAP asset path. Omit to convert the active Hammer document, which must be saved." )] string source = null )
	{
		Asset asset;
		if ( string.IsNullOrEmpty( source ) )
		{
			// The importer reads the saved file, so the active document's edits must be on disk.
			ActiveMap();
			asset = Hammer.MapAsset ?? throw new System.Exception( "This map has never been saved so it has no file - the user needs to save it in Hammer first" );
			if ( Hammer.HasUnsavedChanges ) throw new System.Exception( "The map has unsaved changes - hammer_save saves them before converting" );
		}
		else asset = AssetSystem.FindByPath( source ) ?? throw new System.IO.FileNotFoundException( "VMAP asset not found.", source );
		var result = await MapSceneImporter.ImportAsync( asset, path );
		return new { Scene = result.Scene.ResourcePath, result.Prefabs, result.Warnings };
	}
}
