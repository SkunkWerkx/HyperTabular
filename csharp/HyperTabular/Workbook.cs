using System.Buffers;
using System.Text;
using HyperCast;
using HyperCast.Interop;

namespace HyperTabular;

/// <summary>Which kind of workbook a container holds — told by what is in it, never by its name.</summary>
public enum WorkbookFormat
{
	/// <summary>Sentinel CLR default — never produced.</summary>
	Unspecified = 0,
	/// <summary>Office Open XML (<c>.xlsx</c>).</summary>
	Xlsx = 1,
	/// <summary>OpenDocument (<c>.ods</c>).</summary>
	Ods = 2,
	/// <summary>Apple Numbers (<c>.numbers</c>), each table a sheet.</summary>
	Numbers = 3
}

/// <summary>One sheet of a workbook, as its listing names it.</summary>
public sealed class SheetInfo
{
	internal SheetInfo(string name, bool hidden, byte[] part, uint index)
	{
		Name = name;
		Hidden = hidden;
		Part = part;
		Index = index;
	}

	/// <summary>The sheet's name. (Bytes that are not UTF-8 are replaced.)</summary>
	public string Name { get; }

	/// <summary>Whether the workbook hides the sheet. A hidden sheet reads like any other.</summary>
	public bool Hidden { get; }

	/// <summary>What the core is given to position on the sheet: the XLSX part that holds it; empty for ODS and Numbers.</summary>
	internal byte[] Part { get; }

	/// <summary>The sheet's place among an ODS document's tables, or a Numbers document's.</summary>
	internal uint Index { get; }

	/// <inheritdoc/>
	public override string ToString() => Hidden ? $"{Name} (hidden)" : Name;
}

/// <summary>How a sheet is read.</summary>
/// <param name="HasHeader">Whether the first row delivered is the header rather than data.</param>
/// <param name="SkipEmptyRows">
/// Whether rows with no cell in them — and the rows a gap in the row numbers stands for — are
/// left out rather than delivered as rows of empty cells.
/// </param>
/// <param name="BatchRows">The most rows a batch holds.</param>
public readonly record struct SheetOptions(bool HasHeader = true, bool SkipEmptyRows = true, int BatchRows = 4096)
{
	/// <summary>A header, empty rows skipped, 4096 rows a batch. (<c>default(SheetOptions)</c> is not this: its batch size is zero.)</summary>
	public static readonly SheetOptions Default = new(true, true, 4096);

	/// <summary>The rows of the sheet to pass over at the start of the range, empty ones included. Their cells are not judged, so a bad cell there does not matter.</summary>
	public uint Skip { get; init; }

	/// <summary>The rows to read and discard after those, as <see cref="SkipEmptyRows"/> delivers them, so with it on an empty row does not count.</summary>
	public uint HeaderRow { get; init; }

	/// <summary>The part of the sheet to read; <c>default</c> is all of it.</summary>
	public SheetRange Range { get; init; }

	/// <summary>What stands for no value in every column without tokens of its own: text cells alone can be one.</summary>
	public Tokens Tokens { get; init; }

	/// <summary>
	/// Whether a batch keeps what <see cref="Batch.Origin"/>, <see cref="Batch.Fault"/>'s detail and
	/// <see cref="Batch.Faults"/> read: on unless this turns it off, as <see cref="Dialect.Notes"/> says.
	/// </summary>
	public bool Notes { get; init; } = true;
}

/// <summary>
/// The part of a sheet a read keeps: its corners, 1-based like the <c>A5:F200</c> they are written as,
/// and included, a 0 meaning no limit on that side; <c>default</c> is all of the sheet. The first column
/// is ordinal 0 of a plan, while <see cref="Batch.Line"/> and <see cref="Problem.SourceColumn"/> stay the
/// sheet's own. A range that runs past the sheet's end reads what is there, and adds no rows of its own.
/// (Not <c>Range</c>, which every C# file that uses <c>System</c> already means by the name.)
/// </summary>
public readonly record struct SheetRange
{
	/// <summary>A range from its four numbers, each 1-based, with 0 for no limit on that side: how to say what <c>A5:F200</c> cannot, every row from the fifth, or columns B to D of all of them.</summary>
	/// <param name="firstRow">The first row, or 0 for no limit.</param>
	/// <param name="firstColumn">The first column, <c>A</c> being 1, or 0 for no limit.</param>
	/// <param name="lastRow">The last row, included, or 0 for no limit.</param>
	/// <param name="lastColumn">The last column, included, or 0 for no limit.</param>
	/// <exception cref="ArgumentException">A last comes before its first.</exception>
	public SheetRange(uint firstRow, uint firstColumn, uint lastRow, uint lastColumn)
	{
		if ((firstRow != 0 && lastRow != 0 && firstRow > lastRow) || (firstColumn != 0 && lastColumn != 0 && firstColumn > lastColumn))
			throw new ArgumentException($"Rows {firstRow} to {lastRow}, columns {firstColumn} to {lastColumn} is not a range.");
		FirstRow = firstRow;
		FirstColumn = firstColumn;
		LastRow = lastRow;
		LastColumn = lastColumn;
	}

	/// <summary>The first row, or 0 for no limit.</summary>
	public uint FirstRow { get; }

	/// <summary>The first column, <c>A</c> being 1, or 0 for no limit.</summary>
	public uint FirstColumn { get; }

	/// <summary>The last row, or 0 for no limit.</summary>
	public uint LastRow { get; }

	/// <summary>The last column, or 0 for no limit.</summary>
	public uint LastColumn { get; }

	/// <summary>
	/// Reads <c>A5:F200</c>: both corners, in capitals, the second no less than the first in either
	/// direction. The core reads it, so every binding agrees on what one is.
	/// </summary>
	/// <param name="text">The range.</param>
	/// <exception cref="FormatException">It is not one: <c>A5</c> alone, <c>a5:f200</c> or <c>F200:A5</c>.</exception>
	public static SheetRange Parse(string text) =>
		TryParse(text, out var range) ? range : throw new FormatException($"\"{text}\" is not a range.");

	/// <summary>Reads <c>A5:F200</c> as <see cref="Parse"/> does.</summary>
	/// <param name="text">The range.</param>
	/// <param name="range">What it reads, or <c>default</c>.</param>
	/// <returns><see langword="false"/> if it is not one.</returns>
	public static unsafe bool TryParse(string text, out SheetRange range)
	{
		ArgumentNullException.ThrowIfNull(text);
		var utf8 = Encoding.UTF8.GetBytes(text);
		Native.RawRange raw;
		int code;
		fixed (byte* bytes = utf8)
			code = Native.hypertabular_range_parse(bytes, (nuint)utf8.Length, &raw);
		range = code == Native.Ok ? new SheetRange(raw.FirstRow, raw.FirstColumn, raw.LastRow, raw.LastColumn) : default;
		return code == Native.Ok;
	}
}

/// <summary>
/// A workbook — XLSX, ODS or Numbers — opened for reading through a plan into the batches delimited
/// text is read into.
/// </summary>
/// <remarks>
/// <para>
/// A workbook holds its container's bytes, pinned, and what every sheet reads its cells
/// against: the shared strings and the number-format kind of each cell format, loaded once
/// when it is opened. <see cref="Sheet(int, SheetOptions, ReadOnlySpan{Column})"/> starts a
/// forward-only read of one sheet; several can be open at once, each with its own buffers,
/// all reading from the one workbook, which has to outlive them.
/// </para>
/// <para>
/// The core owns no memory, as for delimited text: every buffer it works in is this
/// binding's, and when a call says one is too small it is grown — keeping what it held,
/// since a workbook part is a compressed stream the read cannot back up through — and the
/// call made again. Not thread-safe.
/// </para>
/// </remarks>
public sealed unsafe class Workbook : IDisposable
{
	/// <summary>The window a part is inflated through starts at the size the core requires.</summary>
	const int WindowMin = 64 * 1024;

	/// <summary>
	/// For the tests: every buffer a workbook call works in starts with room for one element
	/// and no shared-strings bound is asked for, so every call that can stop and resume does —
	/// the grow-and-keep path exercised mid-part.
	/// </summary>
	[ThreadStatic]
	internal static bool Stingy;

	/// <summary>For the tests: how many times the window, the arena and the cell table were grown on this thread.</summary>
	[ThreadStatic]
	internal static (int Window, int Arena, int Cells) Grown;

	internal const string ContractViolation =
		"libhypertabular reported a contract violation — a binding bug, please report it.";

	readonly Pin _pin;
	readonly byte* _container;
	readonly nuint _length;
	/// <summary>The state as opening left it: the template every sheet's own state is copied from.</summary>
	readonly ulong[] _state;
	readonly SheetInfo[] _sheets;
	readonly byte[] _strings;
	readonly Native.RawSpan[] _table;
	readonly byte[] _kinds;
	bool _disposed;

	/// <summary>Opens the workbook in memory the caller holds. Pinned until the workbook is disposed, or collected undisposed; nothing is copied.</summary>
	/// <param name="container">The workbook's bytes.</param>
	/// <exception cref="TabularException">The bytes are not a workbook this reader can read.</exception>
	public Workbook(ReadOnlyMemory<byte> container)
	{
		_pin = new Pin(container);
		_container = _pin.Pointer;
		_length = (nuint)container.Length;
		try
		{
			var size = (int)Native.hypertabular_workbook_state_size();
			_state = GC.AllocateArray<ulong>((size + 7) / 8, pinned: true);
			var scratch = Stingy ? new Scratch(1, 1, 1) : new Scratch(WindowMin, 1024, 64);
			var opened = Open(scratch);
			Format = opened.Format switch
			{
				1 => WorkbookFormat.Xlsx,
				3 => WorkbookFormat.Numbers,
				_ => WorkbookFormat.Ods,
			};
			DateSystem = Abi.ExcelEpochFrom(opened.Epoch) ?? throw new InvalidOperationException(ContractViolation);

			var filled = Settle(scratch.Drive(this, _state, null, Call.Sheets));
			_sheets = new SheetInfo[(int)filled.Rows];
			for (var index = 0; index < _sheets.Length; index++)
			{
				var name = scratch.Cells[index * 3];
				var part = scratch.Cells[index * 3 + 1];
				var last = scratch.Cells[index * 3 + 2];
				_sheets[index] = new SheetInfo(
					Encoding.UTF8.GetString(scratch.Arena.AsSpan((int)name.Offset, name.Length)),
					(last.Offset & 1) != 0,
					scratch.Arena.AsSpan((int)part.Offset, part.Length).ToArray(),
					last.Len);
			}

			// The shared strings take no more room than their part inflates to; asking for it
			// once saves growing into it.
			var bound = (long)Math.Min(opened.StringsBytes, 1UL << 28);
			if (!Stingy && scratch.Arena.Length < bound)
				scratch.Arena = Columns.Grow(scratch.Arena, bound);
			filled = Settle(scratch.Drive(this, _state, null, Call.Strings));
			_strings = Pinned(scratch.Arena.AsSpan(0, (int)filled.ArenaUsed));
			_table = Pinned(scratch.Cells.AsSpan(0, (int)filled.Rows));

			filled = Settle(scratch.Drive(this, _state, null, Call.Styles));
			_kinds = Pinned(scratch.Arena.AsSpan(0, (int)filled.Rows));
		}
		catch
		{
			_pin.Release();
			throw;
		}
	}

	/// <summary>Reads the file at <paramref name="path"/> into memory and opens it.</summary>
	/// <exception cref="TabularException">The file is not a workbook this reader can read.</exception>
	public static Workbook Open(string path) => new(File.ReadAllBytes(path));

	/// <summary>
	/// Reads <paramref name="container"/> to its end and opens what it held — an embedded
	/// resource, a network response, anything that is a stream rather than a file. A workbook
	/// is read from its end (a zip's directory is there), so the whole container is read
	/// first, into pinned memory the workbook then owns: exactly as much as a seekable stream
	/// has left, or a buffer that doubles for one that cannot say. The format is told from the
	/// bytes.
	/// </summary>
	/// <param name="container">The stream, read from where it stands to its end.</param>
	/// <param name="leaveOpen">
	/// Whether the stream is left open. Unless it is, the stream is disposed as soon as it has
	/// been read — the workbook holds its own copy — not when the workbook is.
	/// </param>
	/// <exception cref="TabularException">
	/// The bytes are not a workbook this reader can read; or the stream holds more than
	/// <see cref="int.MaxValue"/> bytes (<see cref="TabularFailure.TooLarge"/>), which a
	/// seekable stream is refused for before anything is allocated.
	/// </exception>
	public Workbook(Stream container, bool leaveOpen = false)
		: this(ReadToEnd(container, leaveOpen))
	{
	}

	/// <summary>Reads <paramref name="container"/> to its end and opens what it held: the <see cref="Workbook(Stream, bool)"/> constructor.</summary>
	/// <param name="container">The stream, read from where it stands to its end.</param>
	/// <param name="leaveOpen">Whether the stream is left open; unless it is, it is disposed as soon as it has been read.</param>
	/// <exception cref="TabularException">The bytes are not a workbook this reader can read, or there are more than <see cref="int.MaxValue"/> of them.</exception>
	public static Workbook Open(Stream container, bool leaveOpen = false) => new(container, leaveOpen);

	/// <summary>
	/// <see cref="Workbook(Stream, bool)"/>, awaiting the stream: for one a browser serves (an
	/// <c>HttpClient</c> response, a picked file), which cannot be read synchronously, or to
	/// observe a cancellation while a large container arrives. Once read, the workbook is in
	/// memory, and its sheets are read synchronously.
	/// </summary>
	/// <param name="container">The stream, read from where it stands to its end.</param>
	/// <param name="leaveOpen">Whether the stream is left open; unless it is, it is disposed (asynchronously) as soon as it has been read.</param>
	/// <param name="cancellationToken">Observed before anything is done, and at every read of the stream.</param>
	/// <exception cref="TabularException">The bytes are not a workbook this reader can read, or there are more than <see cref="int.MaxValue"/> of them.</exception>
	/// <exception cref="OperationCanceledException">The token was cancelled; what had been read is dropped.</exception>
	public static async ValueTask<Workbook> OpenAsync(Stream container, bool leaveOpen = false, CancellationToken cancellationToken = default)
	{
		cancellationToken.ThrowIfCancellationRequested();
		ArgumentNullException.ThrowIfNull(container);
		ReadOnlyMemory<byte> bytes;
		try
		{
			var buffer = Allocate(container);
			var length = 0;
			var probe = new byte[1];
			while (true)
			{
				if (length == buffer.Length)
				{
					// Full: probed for more before anything is grown, so that a stream that
					// told its length truly is read into exactly that.
					if (await container.ReadAsync(probe, cancellationToken).ConfigureAwait(false) == 0)
						break;
					buffer = Larger(buffer);
					buffer[length++] = probe[0];
					continue;
				}
				var read = await container.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
				if (read == 0)
					break;
				length += read;
			}
			bytes = buffer.AsMemory(0, length);
		}
		finally
		{
			if (!leaveOpen)
				await container.DisposeAsync().ConfigureAwait(false);
		}
		return new Workbook(bytes);
	}

	/// <summary>The bytes of <paramref name="container"/> from where it stands to its end, in a pinned buffer.</summary>
	static ReadOnlyMemory<byte> ReadToEnd(Stream container, bool leaveOpen)
	{
		ArgumentNullException.ThrowIfNull(container);
		try
		{
			var buffer = Allocate(container);
			var length = 0;
			Span<byte> probe = stackalloc byte[1];
			while (true)
			{
				if (length == buffer.Length)
				{
					// Full: probed for more before anything is grown, so that a stream that
					// told its length truly is read into exactly that.
					if (container.Read(probe) == 0)
						break;
					buffer = Larger(buffer);
					buffer[length++] = probe[0];
					continue;
				}
				var read = container.Read(buffer, length, buffer.Length - length);
				if (read == 0)
					break;
				length += read;
			}
			return buffer.AsMemory(0, length);
		}
		finally
		{
			if (!leaveOpen)
				container.Dispose();
		}
	}

	/// <summary>
	/// The buffer a stream is read into: exactly what a seekable stream has left — refused
	/// before it is allocated if that is more than an array can hold — or a start to double
	/// from.
	/// </summary>
	static byte[] Allocate(Stream container)
	{
		long remaining = 64 * 1024;
		if (container.CanSeek)
		{
			remaining = Math.Max(container.Length - container.Position, 0);
			if (remaining > int.MaxValue)
				throw TooLarge();
		}
		return GC.AllocateUninitializedArray<byte>((int)remaining, pinned: true);
	}

	/// <summary>Twice the room, holding what <paramref name="buffer"/> held; no more than an array can hold.</summary>
	static byte[] Larger(byte[] buffer)
	{
		if (buffer.Length >= Array.MaxLength)
			throw TooLarge();
		return Columns.Grow(buffer, Math.Max((long)buffer.Length * 2, 64 * 1024));
	}

	static TabularException TooLarge() =>
		new(TabularFailure.TooLarge, "The stream holds more bytes than a workbook can be read from.");

	static T[] Pinned<T>(ReadOnlySpan<T> data) where T : unmanaged
	{
		var copy = GC.AllocateUninitializedArray<T>(data.Length, pinned: true);
		data.CopyTo(copy);
		return copy;
	}

	/// <summary>Opening starts over when it is refused, and reports through its own shape.</summary>
	Native.RawOpened Open(Scratch scratch)
	{
		while (true)
		{
			Native.RawOpened opened;
			var buffers = scratch.Buffers(null);
			var code = Native.hypertabular_workbook_open(Columns.Address(_state), _container, _length, &buffers, &opened);
			// The container is behind a pointer, which keeps neither the workbook nor its pin alive.
			GC.KeepAlive(this);
			switch (code)
			{
				case Native.Ok:
					return opened;
				case Native.ErrWindow:
					scratch.Window = Columns.Grow(scratch.Window, (long)opened.Needed);
					break;
				case Native.ErrArena:
					scratch.Arena = Columns.Grow(scratch.Arena, (long)opened.Needed);
					break;
				case Native.ErrStructure:
					throw TabularException.From(opened.Failure);
				default:
					throw new InvalidOperationException(ContractViolation);
			}
		}
	}

	/// <summary>What a call's answer means: done, or a structural failure; anything else is this binding's bug.</summary>
	internal static Native.RawFilled Settle((int Code, Native.RawFilled Filled) answer) =>
		answer.Code switch
		{
			Native.Ok => answer.Filled,
			Native.ErrStructure => throw TabularException.From(answer.Filled.Failure),
			_ => throw new InvalidOperationException(ContractViolation),
		};

	/// <summary>Which kind of workbook this is.</summary>
	public WorkbookFormat Format { get; }

	/// <summary>The date system the workbook's serials count in: what a date-formatted number is read by.</summary>
	public ExcelEpoch DateSystem { get; }

	/// <summary>The workbook's sheets, in its own order. Sheets that hold no cells (chart sheets, macro sheets) are not among them.</summary>
	public IReadOnlyList<SheetInfo> Sheets => _sheets;

	/// <summary>Starts a read of the sheet at <paramref name="index"/> of <see cref="Sheets"/> through <paramref name="plan"/>.</summary>
	/// <exception cref="ArgumentOutOfRangeException">The workbook has no sheet at that index.</exception>
	/// <exception cref="ArgumentException">A column's numeric format cannot be honoured, or a column's ordinal is 2²⁰ or more.</exception>
	/// <exception cref="TabularException">The sheet, or its header row, is structurally broken.</exception>
	public Sheet Sheet(int index, SheetOptions options, ReadOnlySpan<Column> plan)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		return new Sheet(this, Listed(index), options, plan, bound: true);
	}

	/// <summary>Starts a read of the first sheet named <paramref name="name"/> through <paramref name="plan"/>.</summary>
	/// <exception cref="KeyNotFoundException">The workbook has no sheet by that name.</exception>
	/// <exception cref="ArgumentException">A column's numeric format cannot be honoured, or a column's ordinal is 2²⁰ or more.</exception>
	/// <exception cref="TabularException">The sheet, or its header row, is structurally broken.</exception>
	public Sheet Sheet(string name, SheetOptions options, ReadOnlySpan<Column> plan)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentNullException.ThrowIfNull(name);
		foreach (var sheet in _sheets)
			if (sheet.Name == name)
				return new Sheet(this, sheet, options, plan, bound: true);
		throw new KeyNotFoundException($"The workbook has no sheet named \"{name}\".");
	}

	/// <summary>
	/// Starts a read of the sheet at <paramref name="index"/> of <see cref="Sheets"/> and reads
	/// its header, leaving the plan to <see cref="HyperTabular.Sheet.Bind"/> once the header has
	/// said where each column is.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The workbook has no sheet at that index.</exception>
	/// <exception cref="TabularException">The sheet, or its header row, is structurally broken.</exception>
	public Sheet Sheet(int index, SheetOptions options)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		return new Sheet(this, Listed(index), options, default, bound: false);
	}

	/// <summary>The sheet at <paramref name="index"/> of <see cref="Sheets"/>, or the caller's own index refused.</summary>
	SheetInfo Listed(int index) =>
		(uint)index < (uint)_sheets.Length
			? _sheets[index]
			: throw new ArgumentOutOfRangeException(nameof(index), index, $"The workbook has no sheet at index {index}; it has {_sheets.Length}.");

	/// <summary>
	/// Starts a read of the first sheet named <paramref name="name"/> and reads its header,
	/// leaving the plan to <see cref="HyperTabular.Sheet.Bind"/>.
	/// </summary>
	/// <exception cref="KeyNotFoundException">The workbook has no sheet by that name.</exception>
	/// <exception cref="TabularException">The sheet, or its header row, is structurally broken.</exception>
	public Sheet Sheet(string name, SheetOptions options)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		ArgumentNullException.ThrowIfNull(name);
		foreach (var sheet in _sheets)
			if (sheet.Name == name)
				return new Sheet(this, sheet, options, default, bound: false);
		throw new KeyNotFoundException($"The workbook has no sheet named \"{name}\".");
	}

	internal byte* Container => _container;
	internal nuint Length => _length;
	internal ulong[] State => _state;
	internal byte[] Strings => _strings;
	internal bool Disposed => _disposed;

	/// <summary>The workbook's tables, as a read of one of its sheets is handed them.</summary>
	internal Native.RawBuffers Tables(Native.RawBuffers buffers)
	{
		buffers.Strings = Columns.Address(_strings);
		buffers.StringsLen = (nuint)_strings.Length;
		buffers.Table = Columns.Address(_table);
		buffers.TableLen = (nuint)_table.Length;
		buffers.Kinds = Columns.Address(_kinds);
		buffers.KindsLen = (nuint)_kinds.Length;
		return buffers;
	}

	/// <summary>Releases the container's pin. Sheets read from the workbook are over with it.</summary>
	public void Dispose()
	{
		if (_disposed)
			return;
		_disposed = true;
		_pin.Release();
	}

	/// <summary>The workbook calls that take the shared buffers and may ask to have one grown.</summary>
	internal enum Call
	{
		Sheets,
		Strings,
		Styles,
		Header,
		Fill,
	}

	/// <summary>The buffers a call to the core may ask to have grown: one set for the workbook while it opens, one for each sheet.</summary>
	internal sealed class Scratch(int window, int arena, int cells, int row = 0)
	{
		public byte[] Window = GC.AllocateUninitializedArray<byte>(window, pinned: true);
		public byte[] Arena = GC.AllocateUninitializedArray<byte>(arena, pinned: true);
		public Native.RawSpan[] Cells = GC.AllocateUninitializedArray<Native.RawSpan>(cells, pinned: true);
		public Native.RawSlot[] Row = GC.AllocateUninitializedArray<Native.RawSlot>(row, pinned: true);
		/// <summary>The sheet's tokens as the core reads them: <see langword="null"/> for none.</summary>
		public byte[]? Tokens;

		/// <summary>This scratch as the <c>_with</c> fill takes it.</summary>
		Native.RawBuffersWith BuffersWith(Workbook book, Columns columns)
		{
			var buffers = Buffers(book);
			return new Native.RawBuffersWith
			{
				Size = (uint)sizeof(Native.RawBuffersWith),
				Window = buffers.Window,
				WindowCap = buffers.WindowCap,
				Arena = buffers.Arena,
				ArenaCap = buffers.ArenaCap,
				Cells = buffers.Cells,
				CellsCap = buffers.CellsCap,
				Row = buffers.Row,
				RowCap = buffers.RowCap,
				Strings = buffers.Strings,
				StringsLen = buffers.StringsLen,
				Table = buffers.Table,
				TableLen = buffers.TableLen,
				Kinds = buffers.Kinds,
				KindsLen = buffers.KindsLen,
				Tokens = Tokens is null ? null : Columns.Address(Tokens),
				TokensLen = Tokens is null ? 0 : (nuint)Tokens.Length,
				RowWidths = columns.RowWidths is null ? null : Columns.Address(columns.RowWidths),
			};
		}

		/// <summary>This scratch as the core takes it, with the workbook's tables when a sheet is being read.</summary>
		public Native.RawBuffers Buffers(Workbook? book)
		{
			var buffers = new Native.RawBuffers
			{
				Window = Columns.Address(Window),
				WindowCap = (nuint)Window.Length,
				Arena = Columns.Address(Arena),
				ArenaCap = (nuint)Arena.Length,
				Cells = Columns.Address(Cells),
				CellsCap = (nuint)Cells.Length,
				Row = Columns.Address(Row),
				RowCap = (nuint)Row.Length,
			};
			return book is null ? buffers : book.Tables(buffers);
		}

		/// <summary>
		/// Makes <paramref name="call"/> until it stops asking for room, growing the buffer it
		/// names each time — with what the buffer held kept, which is what lets the core go
		/// on from where it stopped. Returns the code it ended on and what it reported.
		/// </summary>
		/// <param name="book">The workbook the call reads.</param>
		/// <param name="state">The read state the call goes on from.</param>
		/// <param name="columns">The plan's columns, for a fill.</param>
		/// <param name="call">The call.</param>
		/// <param name="rowFollowsCells">
		/// Whether the row's slots are grown with the cell table, keeping what they held — for
		/// the header of a sheet with no plan, whose slots are to hold every cell the header
		/// row has, since a row the sheet repeats is delivered again from them.
		/// </param>
		public (int Code, Native.RawFilled Filled) Drive(Workbook book, ulong[] state, Columns? columns, Call call, bool rowFollowsCells = false)
		{
			var tables = call is Call.Header or Call.Fill;
			while (true)
			{
				Native.RawFilled filled;
				var buffers = Buffers(tables ? book : null);
				var with = call == Call.Fill ? BuffersWith(book, columns!) : default;
				var code = call switch
				{
					Call.Sheets => Native.hypertabular_workbook_sheets(Columns.Address(state), book.Container, book.Length, &buffers, &filled),
					Call.Strings => Native.hypertabular_workbook_strings(Columns.Address(state), book.Container, book.Length, &buffers, &filled),
					Call.Styles => Native.hypertabular_workbook_styles(Columns.Address(state), book.Container, book.Length, &buffers, &filled),
					Call.Header => Native.hypertabular_workbook_header(Columns.Address(state), book.Container, book.Length, &buffers, &filled),
					_ => Native.hypertabular_workbook_fill_with(Columns.Address(state), book.Container, book.Length,
						Columns.Address(columns!.Specs), Columns.Address(columns.Buffers), (nuint)columns.Plan.Length,
						(nuint)columns.BatchRows, &with, &filled),
				};
				// The container is behind a pointer, which keeps neither the workbook nor its pin alive.
				GC.KeepAlive(book);
				switch (code)
				{
					case Native.ErrWindow:
						Window = Columns.Grow(Window, (long)filled.Needed);
						Grown.Window++;
						break;
					case Native.ErrArena:
						Arena = Columns.Grow(Arena, (long)filled.Needed);
						Grown.Arena++;
						break;
					case Native.ErrCells:
						Cells = Columns.Grow(Cells, (long)filled.Needed);
						Grown.Cells++;
						if (rowFollowsCells && Row.Length < Cells.Length)
							Row = Columns.Grow(Row, Cells.Length);
						break;
					default:
						return (code, filled);
				}
			}
		}
	}
}
