using Editor.VmapImport;
using System;
using System.Collections.Generic;
using System.IO;

namespace SceneTests;

/// <summary>
/// Every <c>.vmap</c> in the repo converts into an editor scene, with the engine's own materials, models and textures.
/// </summary>
[TestClass]
public class VmapSceneImportTests
{
	[TestMethod]
	public void EveryVmapInTheRepoImportsAsAScene()
	{
		ThreadSafe.MarkMainThread();
		var game = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
		var files = Directory.EnumerateFiles( game, "*.vmap", SearchOption.AllDirectories )
			.Where( x => !Path.GetRelativePath( game, x ).Replace( '\\', '/' ).StartsWith( "download/" ) )
			.Order( StringComparer.Ordinal ).ToArray();
		Assert.IsTrue( files.Length >= 140, $"found only {files.Length} .vmap files" );

		// What the editor mounts as content, for references outside a map's own folder.
		var previous = Editor.FileSystem.Content;
		var content = new AggregateFileSystem();
		foreach ( var root in new[] { "core", "addons/citizen/Assets", "addons/content/Assets" } )
			if ( Directory.Exists( Path.Combine( game, root ) ) ) content.Mount( new LocalFileSystem( Path.Combine( game, root ) ) );
		Editor.FileSystem.Content ??= content;

		var failures = new List<string>();
		int objects = 0, meshes = 0;
		var assets = Directory.CreateTempSubdirectory( "vmapimport" );
		try
		{
			for ( int i = 0; i < files.Length; i++ )
			{
				var file = files[i];
				try
				{
					// Prefabs a map places are written under the assets folder while its scene is open.
					var folder = assets.CreateSubdirectory( i.ToString() );
					using var import = new MapSceneImporter.InMemoryImport( file, folder.FullName );
					objects += import.Scene.GetAllObjects( false ).Count();
					meshes += import.Scene.Components.GetAll<MeshComponent>( FindMode.EverythingInSelfAndDescendants ).Count();
				}
				catch ( Exception e )
				{
					failures.Add( $"{Path.GetRelativePath( game, file )}: {e.GetType().Name}: {e.Message}" );
				}
			}
		}
		finally
		{
			Editor.FileSystem.Content = previous;
			assets.Delete( true );
		}

		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures ) );
		Assert.IsTrue( objects > 1000 && meshes > 100, $"{objects} objects, {meshes} meshes" );
	}
}
