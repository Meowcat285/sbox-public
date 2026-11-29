using Editor.MeshEditor;

namespace Editor.TerrainEditor;

/// <summary>
/// Brushes you can use
/// </summary>
public class BrushList
{
	public Brush Selected { get; set; }
	public List<Brush> Brushes = new();

	public BrushList()
	{
		LoadAll();
	}

	public void LoadAll()
	{
		// Not available in unit test
		if ( FileSystem.Content is null )
			return;

		foreach ( var filename in FileSystem.Content.FindFile( "materials/tools/terrain/brushes", "*.png" ) )
		{
			Brushes.Add( Brush.LoadFromFile( $"materials/tools/terrain/brushes/{filename}" ) );
		}

		Selected = Brushes.FirstOrDefault();

		// The sculpt falloff curves, as plain round brushes after the image ones.
		foreach ( var curve in Enum.GetValues<SculptFalloff>() )
			Brushes.Add( Brush.FromFalloff( curve ) );
	}
}

public class Brush
{
	public string Name { get; private set; }
	public Texture Texture { get; private set; }
	public Pixmap Pixmap { get; private set; }

	public void Set( string name )
	{
		Texture = Texture.Load( $"materials/tools/terrain/brushes/{name}.png" );
	}

	/// <summary>
	/// A round brush whose weight falls from its center to its edge along <paramref name="curve"/>.
	/// </summary>
	internal static Brush FromFalloff( SculptFalloff curve, int size = 128 )
	{
		var weights = DisplacementEditing.WeightImage( curve, 0f, size );
		var colors = new Color[weights.Length];
		for ( int i = 0; i < weights.Length; i++ )
			colors[i] = new Color( weights[i], weights[i], weights[i], 1f );

		using var bitmap = new Bitmap( size, size );
		bitmap.SetPixels( colors );

		var brush = new Brush();
		brush.Name = $"Falloff {curve}";
		brush.Texture = bitmap.ToTexture();
		brush.Pixmap = Pixmap.FromBitmap( bitmap );
		return brush;
	}

	internal static Brush LoadFromFile( string filename )
	{
		var brush = new Brush();
		brush.Name = System.IO.Path.GetFileNameWithoutExtension( filename );
		brush.Texture = Texture.Load( filename );
		brush.Pixmap = Pixmap.FromFile( FileSystem.Content.GetFullPath( filename ) );
		return brush;
	}
}
