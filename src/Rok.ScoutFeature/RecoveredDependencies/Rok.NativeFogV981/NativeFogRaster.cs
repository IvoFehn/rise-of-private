// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.IO;
using System.Numerics;

namespace Rok.NativeFogV981;

public sealed class NativeFogRaster
{
	private readonly byte[] _bytes;

	public int Side { get; }

	public int CellCount { get; }

	public int ByteCount => _bytes.Length;

	public NativeFogRaster(int side, ReadOnlySpan<byte> bytes)
	{
		if ((side < 1 || side > 8192) ? true : false)
		{
			throw new ArgumentOutOfRangeException("side");
		}
		Side = side;
		CellCount = checked(side * side);
		if (bytes.Length != (CellCount + 7) / 8)
		{
			throw new InvalidDataException("A complete square native fog buffer is required.");
		}
		_bytes = bytes.ToArray();
		int lastBits = CellCount % 8;
		if (lastBits != 0 && (_bytes[^1] | ((1 << lastBits) - 1)) != 255)
		{
			throw new InvalidDataException("Unused high padding bits must remain open.");
		}
	}

	public static NativeFogRaster AllOpen(int side)
	{
		if ((side < 1 || side > 8192) ? true : false)
		{
			throw new ArgumentOutOfRangeException("side");
		}
		byte[] bytes = new byte[(checked(side * side) + 7) / 8];
		Array.Fill(bytes, byte.MaxValue);
		return new NativeFogRaster(side, bytes);
	}

	public bool IsOpen(int x, int y)
	{
		int index = Index(x, y);
		return (_bytes[index / 8] & (1 << index % 8)) != 0;
	}

	public NativeFogRaster WithCell(int x, int y, bool open)
	{
		int index = Index(x, y);
		byte[] bytes = Export();
		byte mask = (byte)(1 << index % 8);
		bytes[index / 8] = (open ? ((byte)(bytes[index / 8] | mask)) : ((byte)(bytes[index / 8] & ~mask)));
		return new NativeFogRaster(Side, bytes);
	}

	public int ClosedCells()
	{
		int result = 0;
		byte[] bytes = _bytes;
		foreach (byte value in bytes)
		{
			result += 8 - BitOperations.PopCount(value);
		}
		return result;
	}

	public byte[] Export()
	{
		return (byte[])_bytes.Clone();
	}

	private int Index(int x, int y)
	{
		if ((uint)x >= Side)
		{
			throw new ArgumentOutOfRangeException("x");
		}
		if ((uint)y >= Side)
		{
			throw new ArgumentOutOfRangeException("y");
		}
		return checked(x * Side + y);
	}
}
