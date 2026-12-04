namespace NexusPdf.Imaging.Scans;

/// <summary>
/// CCITT Group 4 (ITU-T T.6) encoder for 1-bit images, as PDF's
/// /CCITTFaxDecode with /K -1 reads them.
///
/// Ink is coded as black: a reader decodes it to 0 with the default
/// /BlackIs1 false, which is black in a /DeviceGray image and the painted part
/// of an /ImageMask. The data ends with EOFB (the PDF default /EndOfBlock true).
///
/// Written here rather than taken from a library: the codec is a few hundred
/// lines, needs no native code, and the output is checked against libtiff and
/// against MuPDF, PDFium, Poppler and Ghostscript rendering it back.
/// </summary>
public static class CcittG4Encoder
{
    /// <summary>
    /// G4 data of a 1-bit image: one byte per pixel, row after row, non-zero
    /// for ink (black).
    /// </summary>
    public static byte[] Encode(ReadOnlySpan<byte> ink, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (ink.Length < (long)width * height)
            throw new ArgumentException("Too few pixels for the image size.", nameof(ink));

        var writer = new BitWriter(Math.Max(256, width * height / 64));
        // Changing elements of a line, closed by the width twice. The line
        // above the first one is an imaginary white line: no changes.
        var reference = new int[width + 3];
        var coding = new int[width + 3];
        reference[0] = reference[1] = reference[2] = width;

        for (var y = 0; y < height; y++)
        {
            var row = ink.Slice(y * width, width);
            var n = 0;
            var black = false;
            for (var x = 0; x < width; x++)
            {
                if (row[x] != 0 == black) continue;
                coding[n++] = x;
                black = !black;
            }
            coding[n] = coding[n + 1] = coding[n + 2] = width;

            EncodeLine(writer, coding, reference, width);
            (reference, coding) = (coding, reference);
        }

        // EOFB: two EOL codes.
        writer.Write(0x001, 12);
        writer.Write(0x001, 12);
        return writer.ToArray();
    }

    /// <summary>
    /// Changing element i makes the line black when i is even and white when
    /// it is odd (every line starts white).
    /// </summary>
    private static void EncodeLine(BitWriter writer, int[] coding, int[] reference, int width)
    {
        var a0 = -1;
        var black = false;
        var ai = 0;
        var bStart = 0;
        while (true)
        {
            while (coding[ai] <= a0 && coding[ai] < width) ai++;
            var a1 = coding[ai];

            while (reference[bStart] <= a0 && reference[bStart] < width) bStart++;
            var bi = bStart;
            // b1 changes the reference line to the colour opposite a0's.
            if ((bi & 1) != (black ? 1 : 0) && reference[bi] < width) bi++;
            var b1 = reference[bi];
            var b2 = reference[bi] < width ? reference[bi + 1] : width;

            if (b2 < a1)
            {
                writer.Write(0x1, 4); // pass: 0001
                a0 = b2;
            }
            else if (Math.Abs(a1 - b1) <= 3)
            {
                WriteVertical(writer, a1 - b1);
                a0 = a1;
                black = !black;
            }
            else
            {
                var a2 = a1 < width ? coding[ai + 1] : width;
                writer.Write(0x1, 3); // horizontal: 001
                var start = Math.Max(0, a0);
                WriteRun(writer, a1 - start, black);
                WriteRun(writer, a2 - a1, !black);
                a0 = a2;
            }

            if (a0 >= width) break;
        }
    }

    private static void WriteVertical(BitWriter writer, int offset)
    {
        switch (offset)
        {
            case 0: writer.Write(0x1, 1); break;   // V0   1
            case 1: writer.Write(0x3, 3); break;   // VR1  011
            case 2: writer.Write(0x3, 6); break;   // VR2  000011
            case 3: writer.Write(0x3, 7); break;   // VR3  0000011
            case -1: writer.Write(0x2, 3); break;  // VL1  010
            case -2: writer.Write(0x2, 6); break;  // VL2  000010
            case -3: writer.Write(0x2, 7); break;  // VL3  0000010
            default: throw new ArgumentOutOfRangeException(nameof(offset));
        }
    }

    /// <summary>A run as T.4 modified Huffman codes, as libtiff writes it.</summary>
    private static void WriteRun(BitWriter writer, int run, bool black)
    {
        var terminating = black ? BlackTerminatingCodes : WhiteTerminatingCodes;
        var makeup = black ? BlackMakeupCodes : WhiteMakeupCodes;
        while (run >= 2624)
        {
            Put(writer, ExtendedMakeupCodes[12]); // 2560
            run -= 2560;
        }
        if (run >= 64)
        {
            var index = run / 64; // 1..40
            Put(writer, index <= 27 ? makeup[index - 1] : ExtendedMakeupCodes[index - 28]);
            run -= index * 64;
        }
        Put(writer, terminating[run]);
    }

    private static void Put(BitWriter writer, (int Code, int Length) code) =>
        writer.Write(code.Code, code.Length);

    private static (int Code, int Length)[] Parse(string[] codes) =>
        codes.Select(c => (Convert.ToInt32(c, 2), c.Length)).ToArray();

    // ITU-T T.4 tables, runs 0..63.
    private static readonly string[] WhiteTerminating =
    {
        "00110101", "000111", "0111", "1000", "1011", "1100", "1110", "1111",
        "10011", "10100", "00111", "01000", "001000", "000011", "110100", "110101",
        "101010", "101011", "0100111", "0001100", "0001000", "0010111", "0000011", "0000100",
        "0101000", "0101011", "0010011", "0100100", "0011000", "00000010", "00000011", "00011010",
        "00011011", "00010010", "00010011", "00010100", "00010101", "00010110", "00010111", "00101000",
        "00101001", "00101010", "00101011", "00101100", "00101101", "00000100", "00000101", "00001010",
        "00001011", "01010010", "01010011", "01010100", "01010101", "00100100", "00100101", "01011000",
        "01011001", "01011010", "01011011", "01001010", "01001011", "00110010", "00110011", "00110100",
    };

    private static readonly string[] BlackTerminating =
    {
        "0000110111", "010", "11", "10", "011", "0011", "0010", "00011",
        "000101", "000100", "0000100", "0000101", "0000111", "00000100", "00000111", "000011000",
        "0000010111", "0000011000", "0000001000", "00001100111", "00001101000", "00001101100", "00000110111", "00000101000",
        "00000010111", "00000011000", "000011001010", "000011001011", "000011001100", "000011001101", "000001101000", "000001101001",
        "000001101010", "000001101011", "000011010010", "000011010011", "000011010100", "000011010101", "000011010110", "000011010111",
        "000001101100", "000001101101", "000011011010", "000011011011", "000001010100", "000001010101", "000001010110", "000001010111",
        "000001100100", "000001100101", "000001010010", "000001010011", "000000100100", "000000110111", "000000111000", "000000100111",
        "000000101000", "000001011000", "000001011001", "000000101011", "000000101100", "000001011010", "000001100110", "000001100111",
    };

    // Runs 64..1728 in steps of 64.
    private static readonly string[] WhiteMakeup =
    {
        "11011", "10010", "010111", "0110111", "00110110", "00110111", "01100100", "01100101",
        "01101000", "01100111", "011001100", "011001101", "011010010", "011010011", "011010100", "011010101",
        "011010110", "011010111", "011011000", "011011001", "011011010", "011011011", "010011000", "010011001",
        "010011010", "011000", "010011011",
    };

    private static readonly string[] BlackMakeup =
    {
        "0000001111", "000011001000", "000011001001", "000001011011", "000000110011", "000000110100", "000000110101", "0000001101100",
        "0000001101101", "0000001001010", "0000001001011", "0000001001100", "0000001001101", "0000001110010", "0000001110011", "0000001110100",
        "0000001110101", "0000001110110", "0000001110111", "0000001010010", "0000001010011", "0000001010100", "0000001010101", "0000001011010",
        "0000001011011", "0000001100100", "0000001100101",
    };

    // Runs 1792..2560 in steps of 64, the same for both colours.
    private static readonly string[] ExtendedMakeup =
    {
        "00000001000", "00000001100", "00000001101", "000000010010", "000000010011", "000000010100", "000000010101",
        "000000010110", "000000010111", "000000011100", "000000011101", "000000011110", "000000011111",
    };

    private static readonly (int Code, int Length)[] WhiteTerminatingCodes = Parse(WhiteTerminating);
    private static readonly (int Code, int Length)[] BlackTerminatingCodes = Parse(BlackTerminating);
    private static readonly (int Code, int Length)[] WhiteMakeupCodes = Parse(WhiteMakeup);
    private static readonly (int Code, int Length)[] BlackMakeupCodes = Parse(BlackMakeup);
    private static readonly (int Code, int Length)[] ExtendedMakeupCodes = Parse(ExtendedMakeup);

    private sealed class BitWriter
    {
        private byte[] _buffer;
        private int _length;
        private ulong _bits;
        private int _count;

        public BitWriter(int capacity) => _buffer = new byte[capacity];

        public void Write(int code, int length)
        {
            _bits = (_bits << length) | (uint)code;
            _count += length;
            while (_count >= 8)
            {
                _count -= 8;
                Push((byte)(_bits >> _count));
            }
        }

        public byte[] ToArray()
        {
            if (_count > 0)
            {
                Push((byte)(_bits << (8 - _count)));
                _count = 0;
            }
            return _buffer.AsSpan(0, _length).ToArray();
        }

        private void Push(byte value)
        {
            if (_length == _buffer.Length)
                Array.Resize(ref _buffer, _buffer.Length * 2);
            _buffer[_length++] = value;
        }
    }
}
