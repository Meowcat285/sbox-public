namespace Editor;

public static partial class EditorUtility
{
	/// <summary>Converts a VMAP asset into an editable scene at the given path.</summary>
	public static async Task<SceneFile> ImportVmapAsync( Asset source, string scenePath )
	{
		var result = await VmapImport.MapSceneImporter.ImportAsync( source, scenePath );
		foreach ( var warning in result.Warnings ) Log.Warning( warning );
		Log.Info( $"{result.Scene.ResourcePath} is lit by {result.Lighting.Mode}: {result.Lighting.Reason}" );
		return result.Scene;
	}
}
