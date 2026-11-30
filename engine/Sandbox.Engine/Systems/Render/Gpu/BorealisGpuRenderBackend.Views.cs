using Borealis.Backend;
using Borealis.Gpu;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Engine textures made at run time as Borealis textures, for Borealis's draws to read.
/// </summary>
internal sealed partial class BorealisGpuRenderBackend
{
	sealed class BorealisView
	{
		public TextureHandle Handle;
		public BackendTexture Texture;
	}

	readonly ConditionalWeakTable<Texture, BorealisView> borealisViews = new();

	// Lock order: borealisViewsLock, then textureOwners. Nothing takes borealisViewsLock under textureOwners' lock
	readonly object borealisViewsLock = new();

	// A view of an image this backend made holds a lease on it, as a Source 2 material holds its textures: a material that
	// took the view keeps drawing the image after the engine lets go of it (a reloaded mount's textures, in a scene that
	// still holds the materials), and the image goes once both have. The engine's ownership (textureOwners) and the leases
	// are counted under textureOwners' lock, and only that count destroys the image: disposing a view ends its lease
	// (BackendTexture.Lease), as its finalizer does if it's collected undisposed. Ended leases are queued and counted at the
	// next frame (FreeCollectedBackings), on the thread that drives frames
	readonly Dictionary<TextureHandle, int> heldImages = new();
	readonly HashSet<TextureHandle> imagesOnlyViewsHold = new();
	readonly System.Collections.Concurrent.ConcurrentQueue<TextureHandle> endedViewHolds = new();

	/// <summary>A view's lease on its image: ended once, by disposing the view or by its finalizer.</summary>
	sealed class ViewLease( TextureHandle image, System.Collections.Concurrent.ConcurrentQueue<TextureHandle> ended ) : IDisposable
	{
		int done;

		public void Dispose()
		{
			if ( Interlocked.Exchange( ref done, 1 ) != 0 ) return;
			GC.SuppressFinalize( this );
			ended?.Enqueue( image );
		}

		~ViewLease()
		{
			if ( Interlocked.Exchange( ref done, 1 ) == 0 ) ended?.Enqueue( image );
		}

		/// <summary>A view of an image someone else owns (a Borealis frame's target, a material's): disposing it leaves the image alone.</summary>
		public static readonly ViewLease Borrowed = CreateBorrowed();

		static ViewLease CreateBorrowed()
		{
			var lease = new ViewLease( default, null ) { done = 1 };
			GC.SuppressFinalize( lease );
			return lease;
		}
	}

	/// <summary>Images the engine let go of that views still hold, for the tests.</summary>
	internal int ImagesOnlyViewsHold
	{
		get
		{
			lock ( textureOwners ) return imagesOnlyViewsHold.Count;
		}
	}

	/// <summary>Leases views hold on <paramref name="image"/>, counted at the last frame, for the tests.</summary>
	internal int ViewLeasesOn( TextureHandle image )
	{
		lock ( textureOwners ) return heldImages.GetValueOrDefault( image );
	}

	/// <summary>
	/// <paramref name="texture"/>'s copy on this device as a Borealis texture: the same image, which the engine's drawing keeps
	/// writing (a run-time render target a game sets on a scene object's attributes, a screen's panel texture). It's made
	/// readable at the end of every block, so a Borealis frame submitted after reads what the engine last drew. The view
	/// follows the copy if the texture is made again. It holds a lease on an image this backend made: the image outlives the
	/// engine's release of it while the view is alive and undisposed, so what binds the view never reads freed memory.
	/// Disposing the view never destroys the image itself.
	/// </summary>
	internal Borealis.GpuTexture BorealisViewOf( Texture texture )
	{
		lock ( borealisViewsLock )
		{
			var view = borealisViews.GetOrCreateValue( texture );
			for ( int attempt = 0; ; attempt++ )
			{
				var handle = TextureOf( texture );
				if ( view.Texture is { IsValid: true } && view.Handle == handle ) return view.Texture;

				// The lease is taken under the lock the engine's release takes (ReleaseNow), so the image is either still owned
				// or let go of here, never destroyed between the lookup and the lease. One destroyed since the lookup (released
				// meanwhile) is looked up again: the texture's backing now
				ViewLease lease;
				lock ( textureOwners )
				{
					if ( textureOwners.Contains( handle ) || imagesOnlyViewsHold.Contains( handle ) )
					{
						heldImages[handle] = heldImages.GetValueOrDefault( handle ) + 1;
#pragma warning disable CA2000 // The view's BackendTexture takes it (Lease) and disposes it
						lease = new ViewLease( handle, endedViewHolds );
#pragma warning restore CA2000
					}
					else if ( !gpu.IsAlive( handle ) && attempt < 3 ) continue;
					else lease = ViewLease.Borrowed;
				}

				var info = gpu.InfoOf( handle );
				var desc = new Borealis.TextureDesc
				{
					Width = info.Width,
					Height = info.Height,
					Depth = info.Dimension == TextureDimension.Texture3D ? info.Depth : 1,
					Cube = info.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray,
					Format = Borealis.Gpu.Source2.Source2Formats.From( texture.ImageFormat ),
					Samples = Math.Max( info.Samples, 1 ),
					Mips = Math.Max( info.Mips, 1 ),
					RenderTarget = texture.IsRenderTarget,
				};

				view.Handle = handle;
				// Its image's own shape (an array's, a cube array's), which a shader binding it must expect
				view.Texture = new BackendTexture( services, handle, desc, $"Engine texture {info.Width}x{info.Height}" ) { Layout = ImageLayout.ShaderRead, Dimension = info.Dimension, Lease = lease };
				return view.Texture;
			}
		}
	}

	/// <summary>
	/// The engine let go of <paramref name="image"/>, an image this backend made: destroyed now, or once the last view holding
	/// it is gone. Returns whether it was destroyed now. Under textureOwners' lock, with the image no longer among them.
	/// </summary>
	bool LetGoOfImage( TextureHandle image )
	{
		if ( heldImages.ContainsKey( image ) )
		{
			imagesOnlyViewsHold.Add( image );
			return false;
		}

		gpu.Destroy( image );
		return true;
	}

	/// <summary>Count the leases views ended (disposed or collected): an image the engine let go of goes with its last. Under textureOwners' lock.</summary>
	void EndViewHolds()
	{
		while ( endedViewHolds.TryDequeue( out var image ) )
		{
			if ( !heldImages.TryGetValue( image, out var holds ) ) continue;
			if ( holds > 1 )
			{
				heldImages[image] = holds - 1;
				continue;
			}

			heldImages.Remove( image );
			if ( imagesOnlyViewsHold.Remove( image ) ) gpu.Destroy( image );
		}
	}

	/// <summary>
	/// <paramref name="texture"/>'s backing <paramref name="image"/> was released: its view is forgotten here, so only what took
	/// it (a material) keeps it, and its lease on the image, alive. Never under textureOwners' lock (the lock order).
	/// </summary>
	void ForgetView( Texture texture, TextureHandle image )
	{
		System.Diagnostics.Debug.Assert( !Monitor.IsEntered( textureOwners ), "borealisViewsLock is taken before textureOwners" );
		lock ( borealisViewsLock )
		{
			if ( borealisViews.TryGetValue( texture, out var view ) && view.Handle == image ) (view.Texture, view.Handle) = (null, default);
		}
	}
}
