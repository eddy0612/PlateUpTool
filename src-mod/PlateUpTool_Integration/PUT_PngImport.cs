// PUT_PngImport.cs — PNG clipboard import helpers for PUT_Exporter
//
// Handles reading a layout from a PNG image on the Windows clipboard, as produced
// by the web tool's "Copy to Clipboard" button.  Two extraction methods are tried:
//
//   1. tEXt chunk  – A standard PNG metadata chunk with keyword "plateup-v2-export".
//                    Fast, no pixel decoding needed.  Stripped by Discord on upload.
//
//   2. Stego LSBs  – The payload is also written into the least-significant bit of
//                    every R, G, B channel starting at pixel 0, with the "PLUP" magic
//                    header (see writeStegoText / readStegoFromBytes in usePngMetadata.js).
//                    Survives Discord because Discord strips tEXt chunks but preserves
//                    pixel data for PNGs that fall below its re-encode size threshold.
//
// In both cases the raw payload is base64( UTF-8( JSON.stringify({type:"complete",...}) ) ),
// matching encodePayload() in AppliancePalette.vue.  The JSON is deserialized directly
// into PUTState using Newtonsoft.Json, so additionalData arrays are preserved.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

namespace PlateUpTool_Integration
{
    public partial class PUT_Exporter
    {
        // ─────────────────────────────────────────────────────────────────────────────
        // Win32 clipboard P/Invoke
        // ─────────────────────────────────────────────────────────────────────────────

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint RegisterClipboardFormat(string lpszFormat);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll")]
        private static extern UIntPtr GlobalSize(IntPtr hMem);

        // Ceilings for everything this file reads off the clipboard, and why they exist at all: the
        // clipboard is the one input in this mod that any program on the machine can fill with anything -
        // it is not something the web tool produced, it is whatever happened to be copied last.  Going
        // over one of them means "this is not a PlateUpTool design", and the answer is to say so and
        // stop, rather than allocate a giant bitmap or walk a giant chunk list for it.
        //
        // These are calibrated against what the web tool's "Copy to Clipboard" actually produces, because
        // a clipboard export is NOT a small picture: generateGridPreview draws at 42 px a cell, doubled
        // for the export, and addWatermark adds a 28 px strip, so a design is (84*W + 24) x (84*H + 52)
        // pixels.  Real exports measured from this project's own files:
        //   23x15 room -> 1956x1312  = 2,566,272 px,   871,670 bytes, 209 chunks, 34,125 chars of payload
        //   30x17 room -> 2544x1480  = 3,765,120 px, 1,067,483 bytes, 257 chunks, 33,088 chars of payload
        //   (a bigger save of the same room: 1,521,232 bytes and 362 chunks, 56,740 chars of payload)
        // Chrome re-encodes the picture on the way to the clipboard (the same design arrives as 899,235
        // bytes) and writes IDAT chunks 4 KB at a time, which is why the chunk ceiling has to count
        // hundreds of them rather than "a handful".  Every number below is several times the largest
        // genuine export, so it stops a hostile file without ever turning away a real design.
        private const int MaxClipboardPngBytes  = 16 * 1024 * 1024; // picture bytes we will copy out of the clipboard
        private const long MaxPngPixels         = 16_000_000;       // width x height a PNG may claim (a 30x17 export is 3,765,120)
        private const int MaxPngSide            = 8192;             // ...and neither side alone may be longer than this
        private const int MaxPngChunks          = 8192;             // Chrome writes a real export as ~250 IDAT chunks of 4 KB
        private const int MaxPayloadChars       = 2_000_000;        // base64 text hidden in a tEXt chunk or in the pixel bits
        private const int MaxStegoKeyChars      = 64;               // length limit on the names of hidden-text entries ("plateup-v2-export")
        private const int MaxClipboardTextChars = 40_000;           // a design string (MaxStateLength) plus room for the URL wrapped around it

        // ─────────────────────────────────────────────────────────────────────────────
        // JSON deserialization wrapper (encodePayload produces base64 of UTF-8 JSON)
        // ─────────────────────────────────────────────────────────────────────────────

#pragma warning disable CS0649
        private class CompleteExportPayload
        {
            public string type;
            public int roomWidth;
            public int roomHeight;
            public int URLVersion;
            public Dictionary<string, string> walls;
            public List<PUTTab> tabs;
            public List<PUTGridCell> gridCells;
            public List<PUTLabel> labels;
        }
#pragma warning restore CS0649

        // ─────────────────────────────────────────────────────────────────────────────
        // Public entry point called from ReallyImportStage1
        // ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Try to extract a complete PUT layout state from a PNG image on the clipboard.
        /// Tries the tEXt chunk first (fast, no pixel decoding), then stego LSBs
        /// (slower but survives Discord).  Returns null if no suitable PNG is found.
        /// </summary>
        private static PUTState TryImportFromPngClipboard()
        {
            PlateUpTool_Integration.TDbg("TryImportFromPngClipboard: checking for PNG on clipboard");

            byte[] pngBytes = TryReadPngFromClipboard();
            if (pngBytes == null) return null;

            // Method 1: tEXt chunk.  This one only reads the file's own text and never decodes a pixel,
            // so how big the picture claims to be is not its problem: it is tried first, whatever the
            // header says, and a picture too big for method 2 can still import through here.
            PlateUpTool_Integration.TDbg("Trying tEXt chunk extraction...");
            string payload = TryReadPngTextChunk(pngBytes, "plateup-v2-export");
            if (payload != null)
            {
                PlateUpTool_Integration.TDbg("Found payload in tEXt chunk");
                var state = TryDecodePngCompleteState(payload);
                if (state != null) return state;
                PlateUpTool_Integration.TDbg("tEXt payload was not a complete export, trying stego...");
            }

            // Method 2: stego LSB encoding.  This is the method a clipboard export normally needs, because
            // Chrome re-encodes the picture on the way to the clipboard and drops the tEXt chunk with it.
            // It decodes every pixel, and it is System.Drawing that does the allocating, so the size the
            // PNG's own header claims is looked at first: a PNG claiming an enormous canvas is a few bytes
            // of text and an invitation to allocate a giant bitmap, and the header is the only place that
            // number comes from.  A real PlateUpTool export (see the ceilings above) is nowhere near it.
            int pngWidth, pngHeight;
            if (!TryReadPngDimensions(pngBytes, out pngWidth, out pngHeight))
            {
                // TryReadPngDimensions has already said which part of the header it disagreed with.
                PlateUpTool_Integration.TWarn("Clipboard PNG has no IHDR header this mod accepts, so its pixels are not read.");
                return null;
            }
            PlateUpTool_Integration.TDbg("Clipboard PNG is " + pngWidth + "x" + pngHeight);

            PlateUpTool_Integration.TDbg("Trying stego LSB extraction...");
            payload = TryReadStegoFromPng(pngBytes, "plateup-v2-export");
            if (payload != null)
            {
                PlateUpTool_Integration.TDbg("Found payload in stego LSBs");
                var state = TryDecodePngCompleteState(payload);
                if (state != null) return state;
                PlateUpTool_Integration.TDbg("Stego payload was not a complete export");
            }

            PlateUpTool_Integration.TDbg("No complete export found in PNG clipboard");
            return null;
        }

        // ─────────────────────────────────────────────────────────────────────────────
        // Step 1 – read raw PNG bytes from the Windows clipboard (CF_PNG)
        // ─────────────────────────────────────────────────────────────────────────────

        private static byte[] TryReadPngFromClipboard()
        {
            try
            {
                uint cfPng = RegisterClipboardFormat("PNG");
                if (cfPng == 0) { PlateUpTool_Integration.TDbg("RegisterClipboardFormat PNG failed"); return null; }

                if (!OpenClipboard(IntPtr.Zero)) { PlateUpTool_Integration.TDbg("OpenClipboard failed"); return null; }
                try
                {
                    IntPtr hData = GetClipboardData(cfPng);
                    if (hData == IntPtr.Zero) { PlateUpTool_Integration.TDbg("No PNG on clipboard (GetClipboardData returned null)"); return null; }

                    IntPtr ptr = GlobalLock(hData);
                    if (ptr == IntPtr.Zero) { PlateUpTool_Integration.TDbg("GlobalLock failed"); return null; }
                    try
                    {
                        int size = (int)(ulong)GlobalSize(hData);
                        if (size <= 0) { PlateUpTool_Integration.TDbg("GlobalSize returned 0"); return null; }
                        // GlobalSize is the clipboard's own say on how big some other program's data is.  It
                        // is copied into a byte[] here, so it is capped first: the game should not be asked
                        // to hold a picture it has no hope of drawing.
                        if (size > MaxClipboardPngBytes)
                        {
                            PlateUpTool_Integration.TWarn("Clipboard PNG is " + size + " bytes, more than this mod reads (" +
                                MaxClipboardPngBytes + "), so it is ignored.");
                            return null;
                        }
                        byte[] bytes = new byte[size];
                        Marshal.Copy(ptr, bytes, 0, size);
                        PlateUpTool_Integration.TDbg("Read " + size + " bytes of PNG from clipboard");
                        return bytes;
                    }
                    finally { GlobalUnlock(hData); }
                }
                finally { CloseClipboard(); }
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TDbg("TryReadPngFromClipboard failed: " + ex.Message);
                return null;
            }
        }

        // A PNG's own size, read out of its IHDR header.  Reading it by hand is what lets this file judge
        // a picture BEFORE System.Drawing is asked to decode it - a PNG that claims to be 100000x100000 is
        // a few bytes of text and an invitation to allocate a huge bitmap, and the file's own header is the
        // only place that number comes from.
        //
        // Where the bytes actually sit (this is worth spelling out, because reading them from the wrong
        // offset reads the width as the chunk name and rejects every real PNG):
        //
        //   0..7   the 8-byte signature  89 50 4E 47 0D 0A 1A 0A
        //   8..11  the first chunk's length, always 13 for IHDR  -> 00 00 00 0D
        //   12..15 the first chunk's name                        -> "IHDR"
        //   16..19 width, big-endian
        //   20..23 height, big-endian
        //
        // Verified against a genuine export: 89 50 4E 47 0D 0A 1A 0A | 00 00 00 0D | 49 48 44 52 | 00 00 09 F0 | 00 00 05 C8
        // which is a 2544 x 1480 picture - "IHDR" at 12, 2544 at 16, 1480 at 20.
        private static bool TryReadPngDimensions(byte[] png, out int width, out int height)
        {
            width = 0; height = 0;

            // 24 bytes is the signature plus a chunk length, a chunk name and both dimensions.
            if (png == null || png.Length < 24)
            {
                PlateUpTool_Integration.TDbg("PNG header is only " + (png == null ? 0 : png.Length) + " bytes, too short to hold a size");
                return false;
            }

            // 8-byte signature: 0x89 "PNG" 0x0D 0x0A 0x1A 0x0A
            if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47)
            {
                PlateUpTool_Integration.TDbg("Clipboard data does not start with the PNG signature, so it has no IHDR to read");
                return false;
            }

            // IHDR is always the first chunk: its length at 8..11 is 13, its name at 12..15 is "IHDR".
            if (png[8] != 0 || png[9] != 0 || png[10] != 0 || png[11] != 0x0D)
            {
                PlateUpTool_Integration.TWarn("Clipboard PNG's first chunk is " +
                    (((uint)png[8] << 24) | ((uint)png[9] << 16) | ((uint)png[10] << 8) | png[11]) +
                    " bytes long, so it is not the 13-byte IHDR a PNG starts with.");
                return false;
            }
            if (png[12] != 0x49 || png[13] != 0x48 || png[14] != 0x44 || png[15] != 0x52)
            {
                PlateUpTool_Integration.TWarn("Clipboard PNG's first chunk is named \"" +
                    (char)png[12] + (char)png[13] + (char)png[14] + (char)png[15] + "\" rather than \"IHDR\".");
                return false;
            }

            // Big-endian, 32 bits each - kept in longs so the multiplication below cannot wrap
            long w = ((long)png[16] << 24) | ((long)png[17] << 16) | ((long)png[18] << 8) | png[19];
            long h = ((long)png[20] << 24) | ((long)png[21] << 16) | ((long)png[22] << 8) | png[23];

            if (w <= 0 || h <= 0)
            {
                PlateUpTool_Integration.TWarn("Clipboard PNG claims to be " + w + "x" + h + ", which is not a size.");
                return false;
            }
            if (w > MaxPngSide || h > MaxPngSide)
            {
                PlateUpTool_Integration.TWarn("Clipboard PNG claims to be " + w + "x" + h + ", with a side longer than this mod reads (" +
                    MaxPngSide + "), so its pixels are not read.");
                return false;
            }
            if (w * h > MaxPngPixels)
            {
                PlateUpTool_Integration.TWarn("Clipboard PNG claims to be " + w + "x" + h + ", which is more pixels than this mod decodes (" +
                    MaxPngPixels + "), so its pixels are not read.");
                return false;
            }

            width = (int)w; height = (int)h;
            return true;
        }

        // ─────────────────────────────────────────────────────────────────────────────
        // Step 2a – parse a tEXt chunk from raw PNG bytes
        // ─────────────────────────────────────────────────────────────────────────────

        private static string TryReadPngTextChunk(byte[] png, string keyword)
        {
            if (png == null || png.Length < 8) return null;
            // Verify PNG signature: \x89 P N G \r \n \x1a \n
            if (png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return null;

            // Chunk walking is the loop in this file that follows numbers the file itself supplies: every
            // chunk's own length says how far to jump next.  Each jump is checked before it is taken - the
            // declared length has to fit in what is left of the file, the offset has to move forwards, and
            // the number of chunks is capped - so a file that is only pretending to be a PNG runs out of
            // chunks and gives up, instead of indexing past the end of the array or circling here forever.
            int off = 8; // skip 8-byte signature
            for (int chunksSeen = 0; off + 12 <= png.Length && chunksSeen < MaxPngChunks; chunksSeen++)
            {
                uint declared = ((uint)png[off] << 24) | ((uint)png[off + 1] << 16) | ((uint)png[off + 2] << 8) | png[off + 3];
                // A chunk is 12 bytes of bookkeeping (4 length, 4 name, 4 CRC) around its data, so the
                // data itself has to fit in what is left of the file minus those 12.
                if (declared > (uint)(png.Length - off - 12))
                {
                    PlateUpTool_Integration.TWarn("PNG chunk at " + off + " claims " + declared +
                        " bytes, which does not fit in the rest of the file, so this PNG is not read any further.");
                    return null;
                }
                int len = (int)declared;

                string type = "" + (char)png[off + 4] + (char)png[off + 5] + (char)png[off + 6] + (char)png[off + 7];

                if (type == "IEND") break;

                if (type == "tEXt" && len > 0)
                {
                    // tEXt chunk: keyword \0 value  (all Latin-1 / ASCII)
                    int nullIdx = -1;
                    for (int i = 0; i < len; i++) { if (png[off + 8 + i] == 0) { nullIdx = i; break; } }
                    if (nullIdx >= 0)
                    {
                        string kw = Encoding.ASCII.GetString(png, off + 8, nullIdx);
                        if (kw == keyword)
                        {
                            int valStart = off + 8 + nullIdx + 1;
                            int valLen   = len - nullIdx - 1;
                            // This value is what gets un-base64'd and handed to the JSON reader below, so it
                            // gets its own ceiling here as well: a chunk of text that long is not a design.
                            if (valLen > MaxPayloadChars)
                            {
                                PlateUpTool_Integration.TWarn("tEXt chunk '" + kw + "' holds " + valLen + " characters, more than this mod decodes (" +
                                    MaxPayloadChars + "), so it is ignored.");
                            }
                            else
                            {
                                PlateUpTool_Integration.TDbg("Found tEXt chunk: keyword=" + kw + " valLen=" + valLen);
                                return Encoding.ASCII.GetString(png, valStart, valLen);
                            }
                        }
                    }
                }

                // 12 = the 4 length bytes, 4 type bytes and 4 CRC bytes that sit around the chunk's data.
                long next = (long)off + 12 + len;
                if (next <= off) return null;    // a chunk that does not move the walk on would loop forever
                off = (int)next;
            }
            return null;
        }

        // ─────────────────────────────────────────────────────────────────────────────
        // Step 2b – extract stego-encoded value from PNG pixel LSBs
        //
        // Format written by writeStegoText() in usePngMetadata.js:
        //   4 B  magic "PLUP"
        //   4 B  totalLen (big-endian uint32)
        //   [entries until totalLen exhausted]
        //     1 B  keyLen  (0 = end sentinel)
        //     N B  key (ASCII)
        //     4 B  valLen (big-endian uint32)
        //     M B  val (ASCII / base64)
        //
        // Each bit is stored in the LSB of successive R, G, B channels (channel 0=R,
        // 1=G, 2=B) starting at pixel 0, MSB of each byte first.
        // ─────────────────────────────────────────────────────────────────────────────

        private static string TryReadStegoFromPng(byte[] pngBytes, string keyword)
        {
            if (pngBytes == null) return null;
            try
            {
                using (var ms = new MemoryStream(pngBytes))
                using (var bmp = new Bitmap(ms))
                {
                    int w = bmp.Width, h = bmp.Height;

                    // A second net on the picture size, this time the size System.Drawing actually decoded.
                    // TryImportFromPngClipboard checks the header first so a picture this big never gets
                    // allocated at all; this line is for anyone who calls this method another way.
                    if ((long)w * h > MaxPngPixels || w > MaxPngSide || h > MaxPngSide)
                    {
                        PlateUpTool_Integration.TWarn("Stego: refusing to read the " + w + "x" + h + " of pixels in this PNG (" +
                            MaxPngPixels + " is the most this mod walks).");
                        return null;
                    }

                    // How many bits the picture can hold in total.  Kept as a long on purpose: "width x height
                    // x 3" is the multiplication that wraps round to a small number in an int, and the reader
                    // below stops at maxBits, so a wrapped value would quietly chop the payload short.
                    long maxBits = (long)w * h * 3;
                    int bi = 0; // bit index across all R,G,B channels

                    // GetPixel is simpler and avoids stride direction complexity.
                    // For typical export images (~600×500) with payloads up to ~50 KB this
                    // requires reading at most ~130 K pixels, which completes in < 2 s.
                    int ReadByte()
                    {
                        int val = 0;
                        for (int b = 7; b >= 0; b--)
                        {
                            if (bi >= maxBits) break;
                            int pixelIdx = bi / 3;
                            int channel  = bi % 3; // 0=R, 1=G, 2=B (same order as HTML Canvas RGBA)
                            int px = pixelIdx % w;
                            int py = pixelIdx / w;
                            if (py >= h) break;
                            System.Drawing.Color c = bmp.GetPixel(px, py);
                            byte ch = channel == 0 ? c.R : (channel == 1 ? c.G : c.B);
                            val |= (ch & 1) << b;
                            bi++;
                        }
                        return val;
                    }

                    uint ReadU32() =>
                        ((uint)ReadByte() << 24) | ((uint)ReadByte() << 16) |
                        ((uint)ReadByte() <<  8) | (uint)ReadByte();

                    // Verify PLUP magic
                    if (ReadByte() != 0x50 || ReadByte() != 0x4C ||
                        ReadByte() != 0x55 || ReadByte() != 0x50)
                    {
                        PlateUpTool_Integration.TDbg("No PLUP stego magic found");
                        return null;
                    }

                    uint totalLen = ReadU32();
                    PlateUpTool_Integration.TDbg("Stego PLUP totalLen=" + totalLen);

                    // totalLen is the PNG's own word for how much payload it hid, and every step of the walk
                    // below trusts it.  It gets the same ceiling as a tEXt chunk: nothing longer than this is
                    // a PlateUpTool design, and stopping here is what keeps the pixel reading bounded.
                    if (totalLen > MaxPayloadChars)
                    {
                        PlateUpTool_Integration.TWarn("Stego PNG claims " + totalLen + " characters of hidden text, more than this mod decodes (" +
                            MaxPayloadChars + "), so it is ignored.");
                        return null;
                    }

                    uint remaining = totalLen;
                    while (remaining > 0)
                    {
                        int keyLen = ReadByte(); remaining--;
                        if (keyLen == 0) break;
                        if ((uint)keyLen > remaining) return null;
                        if (keyLen > MaxStegoKeyChars)
                        {
                            // Keyword names here are short ("plateup-v2-export"); a longer one is the pixel
                            // data being read as a length, not an entry.
                            PlateUpTool_Integration.TDbg("Stego entry keyword length " + keyLen + " is not a PlateUpTool keyword");
                            return null;
                        }

                        var kwChars = new char[keyLen];
                        for (int i = 0; i < keyLen; i++) { kwChars[i] = (char)ReadByte(); remaining--; }

                        if (remaining < 4) return null;
                        uint valLen = ReadU32(); remaining -= 4;
                        if (valLen > remaining) return null;

                        var valBytes = new byte[valLen];
                        for (int i = 0; i < (int)valLen; i++) { valBytes[i] = (byte)ReadByte(); remaining--; }

                        string kw = new string(kwChars);
                        PlateUpTool_Integration.TDbg("Stego entry: keyword=" + kw + " valLen=" + valLen);
                        if (kw == keyword)
                            return Encoding.ASCII.GetString(valBytes);
                    }

                    PlateUpTool_Integration.TDbg("Stego keyword '" + keyword + "' not found in entries");
                    return null;
                }
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TDbg("TryReadStegoFromPng failed: " + ex.Message);
                return null;
            }
        }

        // ─────────────────────────────────────────────────────────────────────────────
        // Step 3 – decode payload (base64 of UTF-8 JSON) into PUTState
        // ─────────────────────────────────────────────────────────────────────────────

        private static PUTState TryDecodePngCompleteState(string payload)
        {
            if (string.IsNullOrEmpty(payload)) return null;

            // Both extraction paths already capped what they hand over, but this is the point where the text
            // becomes bytes and then objects, so the size is checked here rather than assumed from above.
            if (payload.Length > MaxPayloadChars)
            {
                PlateUpTool_Integration.TWarn("PNG payload is " + payload.Length + " characters, more than this mod decodes (" +
                    MaxPayloadChars + "), so it is ignored.");
                return null;
            }

            try
            {
                byte[] jsonBytes = Convert.FromBase64String(payload);
                string json = Encoding.UTF8.GetString(jsonBytes);
                PlateUpTool_Integration.TDbg("PNG payload JSON (first 200 chars): " + json.Substring(0, Math.Min(200, json.Length)));

                // TypeNameHandling.None on purpose: this JSON came out of a picture somebody else made.  Left
                // switchable, a "$type" entry inside it would be an instruction to build an arbitrary .NET
                // type; this mod only ever wants the handful of fields listed in CompleteExportPayload.
                var data = JsonConvert.DeserializeObject<CompleteExportPayload>(json,
                    new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None });
                if (data == null) { PlateUpTool_Integration.TDbg("Failed to deserialize PNG payload"); return null; }
                if (data.type != "complete")
                {
                    PlateUpTool_Integration.TDbg("PNG payload type='" + data.type + "' is not 'complete' — ignoring");
                    return null;
                }

                // A JSON design is checked against the same ceilings a text design gets in
                // DecodeStateFromUrl, because from here on it IS a text design: the packing in
                // EncodeStateForUrl writes the room size into single header bytes and the cell / wall /
                // label / tab counts into 8- or 16-bit fields, so a number too big for those does not fail,
                // it wraps - 256 becomes 0, 65536 becomes 0 - and the player imports a room nobody designed.
                // Saying no here, while the numbers are still readable, is what stops that.
                if (data.roomWidth <= 0 || data.roomWidth > MaxRoomSide ||
                    data.roomHeight <= 0 || data.roomHeight > MaxRoomSide)
                {
                    PlateUpTool_Integration.TWarn("PNG export claims a " + data.roomWidth + "x" + data.roomHeight +
                        " room, which is not a size this mod can pack (1 to " + MaxRoomSide + "), so it is ignored.");
                    return null;
                }

                int pngCellCount  = data.gridCells == null ? 0 : data.gridCells.Count;
                int pngWallCount  = data.walls     == null ? 0 : data.walls.Count;
                int pngTabCount   = data.tabs      == null ? 0 : data.tabs.Count;
                int pngLabelCount = data.labels    == null ? 0 : data.labels.Count;
                if (pngCellCount > MaxDecodeCells || pngWallCount > MaxDecodeWalls ||
                    pngTabCount > MaxDecodeTabs || pngLabelCount > MaxDecodeLabels)
                {
                    PlateUpTool_Integration.TWarn("PNG export holds " + pngCellCount + " cells, " + pngWallCount + " walls, " +
                        pngTabCount + " tabs and " + pngLabelCount + " labels, which is more than this mod imports, so it is ignored.");
                    return null;
                }

                // Wall keys are "h,x,y" / "v,x,y" text, and EncodeStateForUrl parses them straight into
                // fixed-width bits, so a key that is not a place in this room would quietly become a
                // meaningless number.  Checked while it is still a string.
                if (data.walls != null)
                {
                    foreach (var wall in data.walls)
                    {
                        string[] parts = (wall.Key ?? "").Split(',');
                        int wallX, wallY;
                        // The same shape EncodeStateForUrl itself expects: "h" or "v", then an x, then a y.
                        if (parts.Length < 3 || (parts[0] != "h" && parts[0] != "v") ||
                            !int.TryParse(parts[1], out wallX) || !int.TryParse(parts[2], out wallY) ||
                            wallX < 0 || wallX > data.roomWidth || wallY < 0 || wallY > data.roomHeight)
                        {
                            PlateUpTool_Integration.TWarn("PNG export has a wall entry this mod cannot place (\"" + wall.Key +
                                "\" in a " + data.roomWidth + "x" + data.roomHeight + " room), so it is ignored.");
                            return null;
                        }
                    }
                }

                // Cells the same way: they are packed as one index into the room, so a cell outside the room
                // would end up standing somewhere else in it.
                if (data.gridCells != null)
                {
                    foreach (var cell in data.gridCells)
                    {
                        if (cell.x < 0 || cell.x >= data.roomWidth || cell.y < 0 || cell.y >= data.roomHeight)
                        {
                            PlateUpTool_Integration.TWarn("PNG export has an appliance at (" + cell.x + "," + cell.y +
                                ") which is outside its " + data.roomWidth + "x" + data.roomHeight + " room, so it is ignored.");
                            return null;
                        }
                    }
                }

                var state = new PUTState();
                state.roomWidth  = data.roomWidth;
                state.roomHeight = data.roomHeight;
                state.URLVersion = data.URLVersion;
                state.walls      = data.walls     ?? new Dictionary<string, string>();
                state.tabs       = data.tabs      ?? state.tabs;
                state.gridCells  = data.gridCells ?? new List<PUTGridCell>();
                state.labels     = data.labels    ?? new List<PUTLabel>();

                PlateUpTool_Integration.TDbg("Decoded PNG complete state: " +
                    state.roomWidth + "x" + state.roomHeight + ", " +
                    state.gridCells.Count + " cells, " + state.walls.Count + " walls");
                return state;
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TDbg("TryDecodePngCompleteState failed: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Read a design off this machine's clipboard and hand it back as the encoded state string that
        /// can travel as plain text: a PNG on the clipboard first (tEXt chunk, then stego LSBs, which is
        /// what survives Discord), otherwise the clipboard text (a PlateUpTool URL containing #state=, or
        /// what looks like a raw encoded state).  Returns null and fills `error` with a message for the
        /// player when there is nothing usable.
        ///
        /// Static and instance-free because a *client* runs it when importing into a remote host: the
        /// picture/URL never crosses the network, only the state string it turns into (PUT_Net).  The
        /// host runs the same helper for its own import, so there is one clipboard path to keep correct.
        /// </summary>
        internal static string BuildStateFromClipboard(out string error)
        {
            PUTState pngState = TryImportFromPngClipboard();
            if (pngState != null)
            {
                // A PNG carries a full JSON state rather than the packed string, so pack it here: past
                // this point a picture import and a text import are the same code path.  Everything the
                // importer looks at (room size, walls/doors/hatches, cells, rotations, extra data, tabs)
                // is part of the packed format, so nothing the import needs is lost.
                try
                {
                    string packed = EncodeStateForUrl(pngState);

                    // The same ceiling PUT_Exporter puts on its own export and PUT_Net puts on a design
                    // crossing the network, applied here so a picture is not a way round it.
                    if (packed.Length > PUT_Net.MaxStateLength)
                    {
                        PlateUpTool_Integration.TWarn("BuildStateFromClipboard: the clipboard picture packed to " + packed.Length +
                            " characters, over the " + PUT_Net.MaxStateLength + " this mod works with.");
                        error = "That design is too large to import (" + packed.Length + " characters)";
                        return null;
                    }

                    PlateUpTool_Integration.TDbg("BuildStateFromClipboard: PNG gave " + pngState.roomWidth + "x" +
                        pngState.roomHeight + ", " + pngState.gridCells.Count + " cells, " +
                        pngState.walls.Count + " walls, " + packed.Length + " characters");
                    error = null;
                    return packed;
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TDbg("BuildStateFromClipboard: could not pack PNG state: " + ex.Message);
                    error = "Failed to read the design from the clipboard picture - please report if unexpected";
                    return null;
                }
            }

            string clipboardText = (GUIUtility.systemCopyBuffer ?? "").Trim();
            if (string.IsNullOrEmpty(clipboardText))
            {
                PlateUpTool_Integration.TDbg("BuildStateFromClipboard: clipboard holds neither a PNG nor text");
                error = "Clipboard does not contain anything";
                return null;
            }

            // Clipboard text is the other input here that any program on this machine can fill.  One encoded
            // design, or one URL with a design inside it, is tens of thousands of characters at most, so
            // something far longer is not a PlateUpTool link and is not searched, sliced and decoded.
            if (clipboardText.Length > MaxClipboardTextChars)
            {
                PlateUpTool_Integration.TWarn("BuildStateFromClipboard: clipboard text is " + clipboardText.Length +
                    " characters, which is more than this mod reads (" + MaxClipboardTextChars + ").");
                error = "Clipboard text is too long to be a PlateUpTool design";
                return null;
            }

            // Support both a full URL containing #state= and a raw encoded state: the caller decodes and
            // reports the failure, so a wrong shape here just ends up as its "could not decode" message.
            string encodedState = clipboardText;
            int stateMarker = clipboardText.IndexOf("/#state=");
            if (stateMarker >= 0) encodedState = clipboardText.Substring(stateMarker + 8);
            PlateUpTool_Integration.TDbg("BuildStateFromClipboard: clipboard text, " + encodedState.Length + " characters");

            error = null;
            return encodedState;
        }
    }
}
