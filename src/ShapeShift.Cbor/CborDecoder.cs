// Copyright (c) Andrew Arnott. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Formats.Cbor;
using System.Numerics;

namespace ShapeShift.Cbor;

/// <summary>
/// Reads ShapeShift tokens from a CBOR document.
/// </summary>
public ref struct CborDecoder : IDecoder
{
	/// <summary>
	/// Maximum CBOR reader and writer nesting accepted by this format.
	/// </summary>
	/// <remarks>
	/// This is higher than the serializer's default <c>MaxDepth</c> of 64 so a direct
	/// decoder walk can still traverse nested map keys, while remaining finite so
	/// <see cref="Skip"/> cannot walk an arbitrarily deep hostile document.
	/// </remarks>
	internal const int MaxReaderDepth = 1024;

	private CborReader reader;
	private Frame[] frames;
	private int depth;
	private string? stringBuffer;

	/// <summary>
	/// Initializes a new instance of the <see cref="CborDecoder"/> struct.
	/// </summary>
	/// <param name="cbor">The encoded CBOR document.</param>
	/// <remarks>
	/// A direct decoder walk does not apply <c>SerializationContext.MaxDepth</c>.
	/// The reader therefore uses <see cref="MaxReaderDepth"/> instead of
	/// <see cref="CborReader"/>'s default depth of 64 so nested map keys and other
	/// deep CBOR documents can still be traversed, while still bounding
	/// <see cref="Skip"/>.
	/// </remarks>
	public CborDecoder(ReadOnlyMemory<byte> cbor)
	{
		this.reader = new(
			cbor,
			new CborReaderOptions
			{
				ConformanceMode = CborConformanceMode.Lax,
				AllowMultipleRootLevelValues = true,
				MaxDepth = MaxReaderDepth,
			});
		this.frames = new Frame[8];
	}

	/// <summary>
	/// Gets the number of unread bytes remaining in the document.
	/// </summary>
	public int BytesRemaining => this.reader.BytesRemaining;

	/// <summary>
	/// Gets the underlying CBOR reader for advanced custom converters.
	/// </summary>
	public CborReader Reader => this.reader;

	/// <inheritdoc/>
	public TokenType NextTokenType
	{
		get
		{
			CborReaderState state;
			try
			{
				state = this.reader.PeekState();
			}
			catch (CborContentException ex)
			{
				throw this.MalformedInput(ex);
			}
			catch (InvalidOperationException ex)
			{
				throw this.TokenMismatch(ex);
			}

			// RFC 8949 major type 5: a key may be any data item. Text keys stay property names so
			// string maps and objects keep their existing token stream. Every other key is reported
			// as the data item it is, and the caller reads it with the ordinary value methods.
			if (this.depth > 0 && this.frames[this.depth - 1].IsMap && this.frames[this.depth - 1].ExpectingProperty && state == CborReaderState.EndMap)
			{
				return TokenType.EndMap;
			}

			if (this.depth > 0 && this.frames[this.depth - 1].IsMap && this.frames[this.depth - 1].ExpectingProperty && state is CborReaderState.TextString or CborReaderState.StartIndefiniteLengthTextString)
			{
				return TokenType.PropertyName;
			}

			return state switch
			{
				CborReaderState.StartMap => TokenType.StartMap,
				CborReaderState.EndMap => TokenType.EndMap,
				CborReaderState.StartArray => TokenType.StartVector,
				CborReaderState.EndArray => TokenType.EndVector,
				CborReaderState.Null => TokenType.Null,
				CborReaderState.Boolean => TokenType.Boolean,
				CborReaderState.TextString or CborReaderState.StartIndefiniteLengthTextString => TokenType.String,
				CborReaderState.ByteString or CborReaderState.StartIndefiniteLengthByteString => TokenType.Binary,
				CborReaderState.UnsignedInteger or CborReaderState.NegativeInteger or CborReaderState.HalfPrecisionFloat or CborReaderState.SinglePrecisionFloat or CborReaderState.DoublePrecisionFloat or CborReaderState.Tag or CborReaderState.SimpleValue => TokenType.Number,
				CborReaderState.Finished => TokenType.EndDocument,
				_ => throw new DecoderException($"Unsupported CBOR reader state {state}."),
			};
		}
	}

	/// <inheritdoc/>
	public bool TryReadNull()
	{
		if (this.NextTokenType != TokenType.Null)
		{
			return false;
		}

		this.ReadNull();
		return true;
	}

	/// <inheritdoc/>
	public int? ReadStartMap()
	{
		int? count;
		try
		{
			count = this.reader.ReadStartMap();
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}

		this.Push(isMap: true);
		return count;
	}

	/// <inheritdoc/>
	public void ReadEndMap()
	{
		try
		{
			this.reader.ReadEndMap();
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}

		this.Pop(isMap: true);
		this.CompleteValue();
	}

	/// <inheritdoc/>
	public int? ReadStartVector()
	{
		int? count;
		try
		{
			count = this.reader.ReadStartArray();
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}

		this.Push(isMap: false);
		return count;
	}

	/// <inheritdoc/>
	public void ReadEndVector()
	{
		try
		{
			this.reader.ReadEndArray();
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}

		this.Pop(isMap: false);
		this.CompleteValue();
	}

	/// <inheritdoc/>
	public ReadOnlySpan<char> ReadPropertyName()
	{
		if (this.depth == 0 || !this.frames[this.depth - 1].IsMap || !this.frames[this.depth - 1].ExpectingProperty)
		{
			throw new DecoderException("A CBOR property name must appear directly inside a map.");
		}

		CborReaderState state = this.GetNextCborReaderState();
		if (state is not (CborReaderState.TextString or CborReaderState.StartIndefiniteLengthTextString))
		{
			throw new DecoderException("A CBOR property name must be a text string.");
		}

		try
		{
			this.stringBuffer = this.reader.ReadTextString();
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}

		this.frames[this.depth - 1].ExpectingProperty = false;
		return this.stringBuffer.AsSpan();
	}

	/// <inheritdoc/>
	public void Skip()
	{
		if (this.NextTokenType == TokenType.PropertyName)
		{
			_ = this.ReadPropertyName();
		}

		try
		{
			this.reader.SkipValue(disableConformanceModeChecks: false);
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}

		this.CompleteValue();
	}

	/// <inheritdoc/>
	public void ReadNull()
	{
		try
		{
			this.reader.ReadNull();
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}

		this.CompleteValue();
	}

	/// <inheritdoc/>
	public bool ReadBoolean()
	{
		try
		{
			bool value = this.reader.ReadBoolean();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
	}

	/// <inheritdoc/>
	public long ReadInt64()
	{
		try
		{
			long value = this.reader.ReadInt64();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
		catch (OverflowException ex)
		{
			throw this.NumberTooLarge(ex);
		}
	}

	/// <inheritdoc/>
	public ulong ReadUInt64()
	{
		try
		{
			ulong value = this.reader.ReadUInt64();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
		catch (OverflowException ex)
		{
			throw this.NumberTooLarge(ex);
		}
	}

	/// <inheritdoc/>
	public Int128 ReadInt128()
	{
		try
		{
			Int128 value = checked((Int128)this.reader.ReadBigInteger());
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
		catch (OverflowException ex)
		{
			throw this.NumberTooLarge(ex);
		}
	}

	/// <inheritdoc/>
	public UInt128 ReadUInt128()
	{
		try
		{
			UInt128 value = checked((UInt128)this.reader.ReadBigInteger());
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
		catch (OverflowException ex)
		{
			throw this.NumberTooLarge(ex);
		}
	}

	/// <inheritdoc/>
	public Half ReadHalf()
	{
		try
		{
			Half value = this.reader.ReadHalf();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
	}

	/// <inheritdoc/>
	public float ReadSingle()
	{
		try
		{
			float value = this.reader.ReadSingle();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
	}

	/// <inheritdoc/>
	public double ReadDouble()
	{
		try
		{
			double value = this.reader.ReadDouble();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
	}

	/// <inheritdoc/>
	public decimal ReadDecimal()
	{
		try
		{
			decimal value = this.reader.ReadDecimal();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
		catch (OverflowException ex)
		{
			throw this.NumberTooLarge(ex);
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Tag 0 is an RFC 3339 date/time string parsed with <see cref="System.Globalization.DateTimeStyles.RoundtripKind"/>. Tag 1 is seconds from 1970-01-01T00:00:00Z, as an integer or a floating-point number (RFC 8949 section 3.4.2), and is returned as UTC.
	/// </remarks>
	public DateTime ReadDateTime()
	{
		try
		{
			CborTag tag = this.reader.PeekTag();
			if (tag == CborTag.DateTimeString)
			{
				this.reader.ReadTag();
				string text = this.reader.ReadTextString();
				this.CompleteValue();
				if (!DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime value))
				{
					throw new DecoderException($"\"{text}\" is not a valid RFC 3339 date/time string.");
				}

				return value;
			}

			if (tag == CborTag.UnixTimeSeconds)
			{
				DateTimeOffset value = this.reader.ReadUnixTimeSeconds();
				this.CompleteValue();
				return value.UtcDateTime;
			}

			throw new DecoderException("The CBOR tag is not a date/time.");
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
		catch (ArgumentOutOfRangeException ex)
		{
			throw new DecoderException("The CBOR epoch-based date/time is outside the range of DateTime.", ex);
		}
		catch (OverflowException ex)
		{
			throw new DecoderException("The CBOR epoch-based date/time is outside the range of DateTime.", ex);
		}
	}

	/// <inheritdoc/>
	public TimeSpan ReadTimeSpan() => new(this.ReadInt64());

	/// <inheritdoc/>
	public BigInteger ReadBigInteger()
	{
		try
		{
			BigInteger value = this.reader.ReadBigInteger();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
	}

	/// <inheritdoc/>
	public string ReadString()
	{
		try
		{
			string value = this.reader.ReadTextString();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
	}

	/// <inheritdoc/>
	public ReadOnlySpan<char> ReadCharSpan()
	{
		this.stringBuffer = this.ReadString();
		return this.stringBuffer.AsSpan();
	}

	/// <inheritdoc/>
	public ReadOnlySpan<char> ReadCharSpan(scoped Span<char> buffer, out int charactersWritten)
	{
		charactersWritten = -1;
		return this.ReadCharSpan();
	}

	/// <inheritdoc/>
	public byte[] ReadByteArray()
	{
		try
		{
			byte[] value = this.reader.ReadByteString();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
	}

	/// <inheritdoc/>
	/// <remarks>
	/// Half-precision values, including signed zero, are returned as <see cref="double"/>.
	/// CBOR simple values, including undefined (simple value 23), are returned as their integer code
	/// because the dynamic model has no simple-value type.
	/// Tag 1 (epoch-based date/time) is returned as its numeric seconds offset, whether it appears as a
	/// value or a map key. The tag must wrap an integer or a floating-point number directly. An integer
	/// below <see cref="long.MinValue"/> is a <see cref="ShapeShiftBigInteger"/>. A nested tag is rejected.
	/// Tag 2 and tag 3 are big integers, and tag 4 is a decimal fraction.
	/// </remarks>
	public ShapeShiftNumber ReadDynamicNumber()
	{
		return this.GetNextCborReaderState() switch
		{
			CborReaderState.UnsignedInteger => new ShapeShiftUnsignedInteger(this.ReadUInt64()),
			CborReaderState.NegativeInteger => this.ReadNegativeInteger(),
			CborReaderState.HalfPrecisionFloat => new ShapeShiftFloat(ToDouble(this.ReadHalf())),
			CborReaderState.SinglePrecisionFloat => new ShapeShiftFloat(this.ReadSingle()),
			CborReaderState.DoublePrecisionFloat => new ShapeShiftFloat(this.ReadDouble()),
			CborReaderState.SimpleValue => new ShapeShiftUnsignedInteger((ulong)(byte)this.ReadSimpleValue()),
			CborReaderState.Tag => this.ReadTaggedDynamicNumber(),
			_ => new ShapeShiftDecimal(this.ReadDecimal()),
		};
	}

	/// <summary>
	/// Ensures no trailing CBOR data remains.
	/// </summary>
	/// <exception cref="DecoderException">Thrown when trailing CBOR data remains.</exception>
	public void EnsureEndOfDocument()
	{
		if (this.NextTokenType != TokenType.EndDocument)
		{
			throw new DecoderException("The CBOR input contains trailing data.");
		}
	}

	private static double ToDouble(Half value)
	{
		double result = (double)value;
		if (Half.IsNegative(value) && result == 0)
		{
			return -0.0;
		}

		return result;
	}

	private CborReaderState GetNextCborReaderState()
	{
		try
		{
			return this.reader.PeekState();
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
	}

	private ShapeShiftNumber ReadTaggedDynamicNumber()
	{
		CborTag tag;
		try
		{
			tag = this.reader.PeekTag();
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}

		if (tag == CborTag.UnixTimeSeconds)
		{
			try
			{
				this.reader.ReadTag();
			}
			catch (CborContentException ex)
			{
				throw this.MalformedInput(ex);
			}
			catch (InvalidOperationException ex)
			{
				throw this.TokenMismatch(ex);
			}

			// RFC 8949 section 3.4.2: the content is an integer or a float, never another tag.
			// ReadEpochOffset does not call back into this method, so a nested tag 1 cannot recurse.
			return this.ReadEpochOffset();
		}

		return tag switch
		{
			CborTag.UnsignedBigNum or CborTag.NegativeBigNum => new ShapeShiftBigInteger(this.ReadBigInteger()),
			CborTag.DecimalFraction => new ShapeShiftDecimal(this.ReadDecimal()),
			_ => throw new DecoderException($"CBOR tag {tag} is not a number ShapeShift can represent dynamically."),
		};
	}

	private CborSimpleValue ReadSimpleValue()
	{
		try
		{
			CborSimpleValue value = this.reader.ReadSimpleValue();
			this.CompleteValue();
			return value;
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}
	}

	private ShapeShiftNumber ReadEpochOffset()
	{
		return this.GetNextCborReaderState() switch
		{
			CborReaderState.UnsignedInteger => new ShapeShiftUnsignedInteger(this.ReadUInt64()),
			CborReaderState.NegativeInteger => this.ReadNegativeInteger(),
			CborReaderState.HalfPrecisionFloat => new ShapeShiftFloat(ToDouble(this.ReadHalf())),
			CborReaderState.SinglePrecisionFloat => new ShapeShiftFloat(this.ReadSingle()),
			CborReaderState.DoublePrecisionFloat => new ShapeShiftFloat(this.ReadDouble()),
			_ => throw new DecoderException("CBOR tag 1 content must be an integer or floating-point number of seconds."),
		};
	}

	private ShapeShiftNumber ReadNegativeInteger()
	{
		ulong representation;
		try
		{
			representation = this.reader.ReadCborNegativeIntegerRepresentation();
			this.CompleteValue();
		}
		catch (CborContentException ex)
		{
			throw this.MalformedInput(ex);
		}
		catch (InvalidOperationException ex)
		{
			throw this.TokenMismatch(ex);
		}

		if (representation <= long.MaxValue)
		{
			return new ShapeShiftInteger(-1 - (long)representation);
		}

		return new ShapeShiftBigInteger(BigInteger.MinusOne - new BigInteger(representation));
	}

	private DecoderException MalformedInput(CborContentException exception) => new("The CBOR input is malformed.", exception);

	private DecoderException TokenMismatch(InvalidOperationException exception) => new("The CBOR token does not match the requested value.", exception);

	private DecoderException NumberTooLarge(OverflowException exception) => new("The CBOR number does not fit the requested value.", exception);

	/// <summary>
	/// Records that one data item of the current map has been fully consumed.
	/// </summary>
	/// <remarks>
	/// Keys and values alternate. A container counts as consumed when it ends, not when it starts,
	/// so a map or array used as a key does not also consume the value slot.
	/// <see cref="ReadPropertyName"/> records a text key itself and does not call this method.
	/// </remarks>
	private void CompleteValue()
	{
		if (this.depth > 0 && this.frames[this.depth - 1].IsMap)
		{
			this.frames[this.depth - 1].ExpectingProperty = !this.frames[this.depth - 1].ExpectingProperty;
		}
	}

	private void Push(bool isMap)
	{
		if (this.depth == this.frames.Length)
		{
			Array.Resize(ref this.frames, this.frames.Length * 2);
		}

		this.frames[this.depth++] = new Frame(isMap);
	}

	private void Pop(bool isMap)
	{
		if (this.depth == 0 || this.frames[this.depth - 1].IsMap != isMap)
		{
			throw new DecoderException("The CBOR container end does not match its start.");
		}

		this.depth--;
	}

	private struct Frame(bool isMap)
	{
		internal bool IsMap = isMap;
		internal bool ExpectingProperty = isMap;
	}
}
