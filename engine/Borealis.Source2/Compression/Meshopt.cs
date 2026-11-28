using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Borealis.Source2.Compression;

/// <summary>
/// Decoders for meshoptimizer's vertex and index buffer codecs (<c>meshopt_decodeVertexBuffer</c>,
/// <c>meshopt_decodeIndexBuffer</c>, <c>src/thirdparty/meshoptimizer/src/vertexcodec.cpp</c> and <c>indexcodec.cpp</c>),
/// which compiled models store their vertex and index buffers in. Vertex format versions 0 and 1 (headers
/// <c>0xA0</c>, <c>0xA1</c>) and index format versions 0 and 1 (<c>0xE0</c>, <c>0xE1</c>), the scalar paths.
/// </summary>
/// <remarks>
/// A map's load decodes every model's vertices on the read workers (Construct: about 2,000 models), so the vertex path is
/// written for speed: a packed byte's codes come from a table (with which of them escape to a whole byte), and each
/// channel's deltas run in a loop of their own, straight into the output. The loops are compiled optimized from their first
/// call: a load's first reads ran them unoptimized, with profiling, on every read worker at once.
/// </remarks>
public static unsafe class Meshopt
{
	const int VertexBlockSizeBytes = 8192;
	const int VertexBlockMaxSize = 256;
	const int ByteGroupSize = 16;
	const int ByteGroupDecodeLimit = 24;
	const int TailMinSizeV0 = 32;
	const int TailMinSizeV1 = 24;

	/// <summary>
	/// Per packed byte, for 1, 2 and 4 bits a code (at <c>[bits / 2 * 256 + byte]</c>): its codes in order, a byte each from
	/// the lowest, and in <see cref="Escapes"/> which of them are the largest code (an escape to the whole byte that follows
	/// the group). 1-bit codes are stored with each byte's bits reversed.
	/// </summary>
	static readonly ulong[] Codes = MakeCodes( out Escapes );
	static readonly byte[] Escapes;

	static ulong[] MakeCodes( out byte[] escapes )
	{
		var codes = new ulong[3 * 256];
		escapes = new byte[3 * 256];
		foreach ( var bits in (ReadOnlySpan<int>)[1, 2, 4] )
		{
			var max = (1 << bits) - 1;
			for ( int b = 0; b < 256; b++ )
			{
				var value = bits == 1 ? ReverseBits( (byte)b ) : b;
				ulong packed = 0;
				var escape = 0;
				var n = 0;
				for ( int shift = 8 - bits; shift >= 0; shift -= bits, n++ )
				{
					var code = (value >> shift) & max;
					packed |= (ulong)code << (n * 8);
					if ( code == max ) escape |= 1 << n;
				}

				codes[bits / 2 * 256 + b] = packed;
				escapes[bits / 2 * 256 + b] = (byte)escape;
			}
		}

		return codes;
	}

	/// <summary>
	/// Decode <paramref name="count"/> vertices of <paramref name="stride"/> bytes (a multiple of 4, at most 256).
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	public static byte[] DecodeVertexBuffer( ReadOnlySpan<byte> source, int count, int stride )
	{
		if ( stride <= 0 || stride > 256 || stride % 4 != 0 ) throw new InvalidDataException( $"Vertex size {stride} can't be meshopt encoded" );
		if ( source.Length < 1 ) throw new InvalidDataException( "Empty meshopt vertex buffer" );

		var header = source[0];
		if ( (header & 0xF0) != 0xA0 ) throw new InvalidDataException( $"Not a meshopt vertex buffer (header {header:X2})" );
		var version = header & 0x0F;
		if ( version > 1 ) throw new InvalidDataException( $"Meshopt vertex codec version {version} isn't supported" );

		var tailSize = stride + (version == 0 ? 0 : stride / 4);
		var tailPadded = Math.Max( tailSize, version == 0 ? TailMinSizeV0 : TailMinSizeV1 );
		if ( source.Length - 1 < tailPadded ) throw new InvalidDataException( "Meshopt vertex buffer is too short" );

		// Every byte of every vertex is written by its channel's deltas
		var output = GC.AllocateUninitializedArray<byte>( count * stride );
		var blockSize = Math.Min( (VertexBlockSizeBytes / stride) & ~(ByteGroupSize - 1), VertexBlockMaxSize );
		var data = 1;
		var end = source.Length;

		// The block's byte planes, one of each vertex's bytes per plane, a plane's last group running into the next's start
		var planes = stackalloc byte[VertexBlockMaxSize * 4 + ByteGroupSize];
		var lastVertex = stackalloc byte[256];
		source[^tailSize..][..stride].CopyTo( new Span<byte>( lastVertex, stride ) );

		fixed ( byte* src = source )
		fixed ( byte* outBytes = output )
		{
			var channels = version == 0 ? null : src + end - tailSize + stride;
			for ( var offset = 0; offset < count; offset += blockSize )
			{
				var vertices = Math.Min( blockSize, count - offset );
				data = DecodeVertexBlock( src, data, end, outBytes + (long)offset * stride, vertices, stride, lastVertex, channels, version, planes );
			}
		}

		if ( end - data != tailPadded ) throw new InvalidDataException( "Meshopt vertex buffer has data left over" );
		return output;
	}

	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	static int DecodeVertexBlock( byte* src, int data, int end, byte* output, int count, int stride, byte* lastVertex, byte* channels, int version, byte* planes )
	{
		var aligned = (count + ByteGroupSize - 1) & ~(ByteGroupSize - 1);
		var controlSize = version == 0 ? 0 : stride / 4;
		if ( end - data < controlSize ) throw new InvalidDataException( "Meshopt vertex block is truncated" );
		var control = data;
		data += controlSize;

		for ( int k = 0; k < stride; k += 4 )
		{
			var controlByte = version == 0 ? 0 : src[control + k / 4];
			for ( int j = 0; j < 4; j++ )
			{
				var mode = (controlByte >> (j * 2)) & 3;
				var target = planes + j * count;
				if ( mode == 3 )
				{
					// Literal bytes
					if ( end - data < count ) throw new InvalidDataException( "Meshopt vertex block is truncated" );
					Buffer.MemoryCopy( src + data, target, count, count );
					data += count;
				}
				else if ( mode == 2 )
				{
					new Span<byte>( target, count ).Clear();
				}
				else
				{
					data = DecodeBytes( src, data, end, target, aligned, version, mode );
				}
			}

			var channel = version == 0 ? 0 : channels[k / 4];
			switch ( channel & 3 )
			{
				case 0:
					ByteDeltas( planes, output + k, count, stride, lastVertex + k );
					break;
				case 1:
					ShortDeltas( planes, output + k, count, stride, lastVertex + k );
					break;
				case 2:
					XorDeltas( planes, output + k, count, stride, lastVertex + k, (32 - (channel >> 4)) & 31 );
					break;
				default:
					throw new InvalidDataException( $"Meshopt vertex channel {channel} isn't valid" );
			}
		}

		Buffer.MemoryCopy( output + (long)stride * (count - 1), lastVertex, stride, stride );
		return data;
	}

	/// <summary>
	/// Byte groups of 16, each 0, 1, 2, 4 or 8 bits per byte (by a 2-bit header per group: version 0 picks from 0, 2, 4 and
	/// 8; version 1 from 0, 1, 2, 4 or, in mode 1, 1, 2, 4, 8), with values at the largest code escaping to a whole byte that
	/// follows the group.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	static int DecodeBytes( byte* src, int data, int end, byte* output, int size, int version, int mode )
	{
		var headerSize = (size / ByteGroupSize + 3) / 4;
		if ( end - data < headerSize ) throw new InvalidDataException( "Meshopt byte groups are truncated" );
		var header = data;
		data += headerSize;

		// Bits per byte by the header's 2 bits, a byte each: version 0's 0, 2, 4, 8; version 1's 0, 1, 2, 4 (mode 0) or 1, 2, 4, 8 (mode 1)
		var bitsOf = version == 0 ? 0x08040200u : mode == 0 ? 0x04020100u : 0x08040201u;
		for ( int i = 0; i < size; i += ByteGroupSize )
		{
			if ( end - data < ByteGroupDecodeLimit ) throw new InvalidDataException( "Meshopt byte groups are truncated" );
			var group = i / ByteGroupSize;
			var bits = (int)(bitsOf >> (((src[header + group / 4] >> ((group % 4) * 2)) & 3) * 8)) & 0xFF;
			data = DecodeBytesGroup( src, data, output + i, bits );
		}

		return data;
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	static int DecodeBytesGroup( byte* src, int data, byte* output, int bits )
	{
		switch ( bits )
		{
			case 0:
				Unsafe.WriteUnaligned( output, 0ul );
				Unsafe.WriteUnaligned( output + 8, 0ul );
				return data;
			case 8:
				Unsafe.WriteUnaligned( output, Unsafe.ReadUnaligned<ulong>( src + data ) );
				Unsafe.WriteUnaligned( output + 8, Unsafe.ReadUnaligned<ulong>( src + data + 8 ) );
				return data + ByteGroupSize;
		}

		// Packed codes, high bits first within each byte; the escapes' bytes follow the packed ones, in order
		var packed = src + data;
		var packedBytes = ByteGroupSize * bits / 8;
		var escape = src + data + packedBytes;
		var perByte = 8 / bits;
		var table = bits / 2 * 256;
		fixed ( ulong* codes = Codes )
		fixed ( byte* escapes = Escapes )
		{
			for ( int b = 0; b < packedBytes; b++ )
			{
				var value = packed[b];
				var at = output + b * perByte;
				var code = codes[table + value];
				switch ( bits )
				{
					case 1: Unsafe.WriteUnaligned( at, code ); break;
					case 2: Unsafe.WriteUnaligned( at, (uint)code ); break;
					default: Unsafe.WriteUnaligned( at, (ushort)code ); break;
				}

				for ( uint mask = escapes[table + value]; mask != 0; mask &= mask - 1 )
					at[BitOperations.TrailingZeroCount( mask )] = *escape++;
			}
		}

		return (int)(escape - src);
	}

	static byte ReverseBits( byte value ) => (byte)((((ulong)value * 0x80200802ul) & 0x0884422110ul) * 0x0101010101ul >> 32);

	/// <summary>A 4-byte column of byte deltas (zigzag), from its four planes.</summary>
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	static void ByteDeltas( byte* planes, byte* output, int count, int stride, byte* last )
	{
		for ( int j = 0; j < 4; j++ )
		{
			var plane = planes + j * count;
			var previous = last[j];
			var at = output + j;
			for ( int i = 0; i < count; i++, at += stride )
			{
				var value = plane[i];
				previous = (byte)(((byte)-(value & 1) ^ (value >> 1)) + previous);
				*at = previous;
			}
		}
	}

	/// <summary>A 4-byte column of two 16-bit deltas (zigzag), from its four planes.</summary>
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	static void ShortDeltas( byte* planes, byte* output, int count, int stride, byte* last )
	{
		for ( int j = 0; j < 4; j += 2 )
		{
			var low = planes + j * count;
			var high = low + count;
			var previous = Unsafe.ReadUnaligned<ushort>( last + j );
			var at = output + j;
			for ( int i = 0; i < count; i++, at += stride )
			{
				var value = (uint)(low[i] | (high[i] << 8));
				previous = (ushort)(((0 - (value & 1)) ^ (value >> 1)) + previous);
				Unsafe.WriteUnaligned( at, previous );
			}
		}
	}

	/// <summary>A 4-byte column as one 32-bit value rotated left and xored with the vertex before, from its four planes.</summary>
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	static void XorDeltas( byte* planes, byte* output, int count, int stride, byte* last, int rotate )
	{
		var p0 = planes;
		var p1 = planes + count;
		var p2 = planes + count * 2;
		var p3 = planes + count * 3;
		var previous = Unsafe.ReadUnaligned<uint>( last );
		var at = output;
		for ( int i = 0; i < count; i++, at += stride )
		{
			var value = p0[i] | ((uint)p1[i] << 8) | ((uint)p2[i] << 16) | ((uint)p3[i] << 24);
			previous = BitOperations.RotateLeft( value, rotate ) ^ previous;
			Unsafe.WriteUnaligned( at, previous );
		}
	}

	/// <summary>
	/// Decode a triangle list of <paramref name="count"/> indices, each <paramref name="indexSize"/> bytes (2 or 4).
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	public static byte[] DecodeIndexBuffer( ReadOnlySpan<byte> source, int count, int indexSize )
	{
		if ( count % 3 != 0 ) throw new InvalidDataException( $"Meshopt index buffers hold triangles; {count} indices isn't" );
		if ( indexSize is not (2 or 4) ) throw new InvalidDataException( $"Index size {indexSize} can't be meshopt encoded" );
		if ( source.Length < 1 + count / 3 + 16 ) throw new InvalidDataException( "Meshopt index buffer is too short" );
		if ( (source[0] & 0xF0) != 0xE0 ) throw new InvalidDataException( $"Not a meshopt index buffer (header {source[0]:X2})" );
		var version = source[0] & 0x0F;
		if ( version > 1 ) throw new InvalidDataException( $"Meshopt index codec version {version} isn't supported" );

		Span<uint> edgeA = stackalloc uint[16];
		Span<uint> edgeB = stackalloc uint[16];
		Span<uint> vertexFifo = stackalloc uint[16];
		edgeA.Fill( uint.MaxValue );
		edgeB.Fill( uint.MaxValue );
		vertexFifo.Fill( uint.MaxValue );
		int edgeOffset = 0, vertexOffset = 0;
		uint next = 0, last = 0;
		var fecMax = version >= 1 ? 13 : 15;

		var output = new byte[count * indexSize];
		var written = 0;
		var code = 1;
		var codeEnd = code + count / 3;
		var data = codeEnd;
		var safeEnd = source.Length - 16;
		var codeAux = source[safeEnd..];

		void PushVertex( Span<uint> fifo, uint v, ref int offset, int advance = 1 )
		{
			fifo[offset] = v;
			offset = (offset + advance) & 15;
		}

		void PushEdge( Span<uint> a, Span<uint> b, uint ea, uint eb, ref int offset )
		{
			a[offset] = ea;
			b[offset] = eb;
			offset = (offset + 1) & 15;
		}

		void Write( Span<byte> into, ref int at, uint a, uint b, uint c )
		{
			if ( indexSize == 2 )
			{
				BinaryPrimitives.WriteUInt16LittleEndian( into[at..], (ushort)a );
				BinaryPrimitives.WriteUInt16LittleEndian( into[(at + 2)..], (ushort)b );
				BinaryPrimitives.WriteUInt16LittleEndian( into[(at + 4)..], (ushort)c );
				at += 6;
			}
			else
			{
				BinaryPrimitives.WriteUInt32LittleEndian( into[at..], a );
				BinaryPrimitives.WriteUInt32LittleEndian( into[(at + 4)..], b );
				BinaryPrimitives.WriteUInt32LittleEndian( into[(at + 8)..], c );
				at += 12;
			}
		}

		while ( code < codeEnd )
		{
			var codeTri = source[code++];
			if ( codeTri < 0xF0 )
			{
				// An edge from the edge fifo, and a vertex that's new, from the vertex fifo or free
				var fe = codeTri >> 4;
				var slot = (edgeOffset - 1 - fe) & 15;
				var a = edgeA[slot];
				var b = edgeB[slot];
				uint c;

				var fec = codeTri & 15;
				if ( fec < fecMax )
				{
					var cf = vertexFifo[(vertexOffset - 1 - fec) & 15];
					c = fec == 0 ? next : cf;
					var fec0 = fec == 0 ? 1 : 0;
					next += (uint)fec0;
					PushVertex( vertexFifo, c, ref vertexOffset, fec0 );
				}
				else
				{
					if ( data > safeEnd ) throw new InvalidDataException( "Meshopt index buffer is truncated" );
					last = c = fec != 15 ? last + (uint)(fec * 2 - 27) : DecodeIndex( source, ref data, last );
					PushVertex( vertexFifo, c, ref vertexOffset );
				}

				PushEdge( edgeA, edgeB, c, b, ref edgeOffset );
				PushEdge( edgeA, edgeB, a, c, ref edgeOffset );
				Write( output, ref written, a, b, c );
			}
			else if ( codeTri < 0xFE )
			{
				// Three vertices, each new or from the vertex fifo, by the code aux table
				var aux = codeAux[codeTri & 15];
				var feb = aux >> 4;
				var fec = aux & 15;

				var a = next++;
				var bf = vertexFifo[(vertexOffset - feb) & 15];
				var b = feb == 0 ? next : bf;
				var feb0 = feb == 0 ? 1 : 0;
				next += (uint)feb0;

				var cf = vertexFifo[(vertexOffset - fec) & 15];
				var c = fec == 0 ? next : cf;
				var fec0 = fec == 0 ? 1 : 0;
				next += (uint)fec0;

				Write( output, ref written, a, b, c );
				PushVertex( vertexFifo, a, ref vertexOffset );
				PushVertex( vertexFifo, b, ref vertexOffset, feb0 );
				PushVertex( vertexFifo, c, ref vertexOffset, fec0 );
				PushEdge( edgeA, edgeB, b, a, ref edgeOffset );
				PushEdge( edgeA, edgeB, c, b, ref edgeOffset );
				PushEdge( edgeA, edgeB, a, c, ref edgeOffset );
			}
			else
			{
				// The same with a full code aux byte, and free indices
				if ( data > safeEnd ) throw new InvalidDataException( "Meshopt index buffer is truncated" );
				var aux = source[data++];
				var fea = codeTri == 0xFE ? 0 : 15;
				var feb = aux >> 4;
				var fec = aux & 15;
				if ( aux == 0 ) next = 0;

				var a = fea == 0 ? next++ : 0;
				var b = feb == 0 ? next++ : vertexFifo[(vertexOffset - feb) & 15];
				var c = fec == 0 ? next++ : vertexFifo[(vertexOffset - fec) & 15];

				if ( fea == 15 ) last = a = DecodeIndex( source, ref data, last );
				if ( feb == 15 ) last = b = DecodeIndex( source, ref data, last );
				if ( fec == 15 ) last = c = DecodeIndex( source, ref data, last );

				Write( output, ref written, a, b, c );
				PushVertex( vertexFifo, a, ref vertexOffset );
				PushVertex( vertexFifo, b, ref vertexOffset, feb == 0 || feb == 15 ? 1 : 0 );
				PushVertex( vertexFifo, c, ref vertexOffset, fec == 0 || fec == 15 ? 1 : 0 );
				PushEdge( edgeA, edgeB, b, a, ref edgeOffset );
				PushEdge( edgeA, edgeB, c, b, ref edgeOffset );
				PushEdge( edgeA, edgeB, a, c, ref edgeOffset );
			}
		}

		if ( data != safeEnd ) throw new InvalidDataException( "Meshopt index buffer has data left over" );
		return output;
	}

	/// <summary>A zigzag delta from <paramref name="last"/>, as up to five 7-bit groups.</summary>
	static uint DecodeIndex( ReadOnlySpan<byte> source, ref int data, uint last )
	{
		uint value = source[data++];
		if ( value >= 128 )
		{
			value &= 127;
			var shift = 7;
			for ( int i = 0; i < 4; i++ )
			{
				var group = source[data++];
				value |= (uint)(group & 127) << shift;
				shift += 7;
				if ( group < 128 ) break;
			}
		}

		var delta = (value >> 1) ^ (uint)-(int)(value & 1);
		return last + delta;
	}
}
