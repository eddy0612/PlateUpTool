using Kitchen;
using Kitchen.Layouts;
using KitchenMods;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Unity.Entities;
using Unity.Collections;
using UnityEngine;
using System.Diagnostics;
using System.Reflection;
using KitchenData;

namespace PlateUpTool_Integration
{
    public partial class PUT_Exporter : RestaurantSystem, IModSystem
    {

        // ======================================================================================================================
        // Below code all produced by AI to represent the state object maintained in the JavaScript web based tool
        // ======================================================================================================================
        // State model matching src/store/restaurant.js DEFAULT_STATE
        public class PUTTab { public string id; public string label; public PUTTab() {} public PUTTab(string id, string label) { this.id = id; this.label = label; } }
        public class PUTGridCell { public int x; public int y; public int applianceId; public int rotation; public int extraData; public List<string> tabIds; public string iid; public List<int> additionalData; public bool owned; }
        public class PUTLabel { public string id; public int? x; public int? y; public int? x2; public int? y2; public string text; public string anchorIid; public int? anchorX; public int? anchorY; }
        public class PUTState {
            public List<PUTTab> tabs = new List<PUTTab>() { new PUTTab("complete","Preview"), new PUTTab("structure","Structure"), new PUTTab("main","Generated") };
            public string activeTabId = "main";
            public int URLVersion = 0;
            public double zoom = 1.0; // not serialized
            public int roomWidth = 16;
            public int roomHeight = 12;
            public string filterText = ""; // not serialized
            public Dictionary<string,string> walls = new Dictionary<string,string>();
            public List<PUTGridCell> gridCells = new List<PUTGridCell>();
            public List<PUTLabel> labels = new List<PUTLabel>();
        }

        // Working data for ReallyImport
        private class GameAppliance {
            public int putX, putY;           // PUT grid coordinates
            public float worldX, worldZ;     // game world coordinates
            public int applianceId;          // effective game ID (after grabber/icecream overrides)
            public int altId;                // canonical alias from MapGameId (0 = none)
            public int rotation;             // 0-3
            public int extraData;            // teleporter GroupID or 0
            public List<int> additionalData;  // non-null when appliance is a configured smart grabber, blueprint store or frozen prep station
            public Entity entity;
        }

        // Pairing of an imported cell to the game appliance that will fulfil it
        private struct ImportPairing {
            public PUTGridCell imported;
            public GameAppliance game;
            public ImportPairing(PUTGridCell imported, GameAppliance game) { this.imported = imported; this.game = game; }
        }

        // In-memory state instance you can populate with the helpers below
        private PUTState exportState = new PUTState();

        // --- Setter helpers (call these from your mod code to prepare a state) ---
        private void SetRoomSize(int width, int height) { exportState.roomWidth = width; exportState.roomHeight = height; }
        private void SetURLVersion(int o) { exportState.URLVersion = o; }
        private void SetTabs(List<PUTTab> tabs) { exportState.tabs = tabs ?? new List<PUTTab>(); }
        private void ClearCells() { exportState.gridCells.Clear(); }
        private void AddCell(int x, int y, int applianceId, int rotation = 0, int extraData = 0, List<string> tabIds = null, string iid = null, List<int> additionalData = null) {
            // owned = true: appliances exported from the game physically exist in the kitchen
            exportState.gridCells.Add(new PUTGridCell { x = x, y = y, applianceId = applianceId, rotation = rotation, extraData = extraData, tabIds = tabIds ?? new List<string>(), iid = iid, additionalData = additionalData, owned = true });
        }
        private void ClearWalls() { exportState.walls.Clear(); }
        private void AddWall(char orient, int x, int y, string type) { exportState.walls[$"{orient},{x},{y}"] = type; }
        private void ClearLabels() { exportState.labels.Clear(); }
        private void AddLabel(string id, int? x2, int? y2, string text, string anchorIid = null, int? anchorX = null, int? anchorY = null) {
            exportState.labels.Add(new PUTLabel { id = id, x2 = x2, y2 = y2, text = text, anchorIid = anchorIid, anchorX = anchorX, anchorY = anchorY });
        }

        // --- Bit writer and base64url encoder to match JS implementation ---
        private class BitWriter {
            private List<byte> _bytes = new List<byte>();
            private int _cur = 0;
            private int _bits = 0;
            public void Write(int value, int n) {
                for (int i = n - 1; i >= 0; --i) {
                    _cur = (_cur << 1) | ((value >> i) & 1);
                    _bits++;
                    if (_bits == 8) { _bytes.Add((byte)_cur); _cur = 0; _bits = 0; }
                }
            }
            public byte[] Finish() {
                if (_bits > 0) { _bytes.Add((byte)(_cur << (8 - _bits))); _bits = 0; _cur = 0; }
                return _bytes.ToArray();
            }
        }

        private static string Base64UrlEncode(byte[] bytes) {
            string s = Convert.ToBase64String(bytes);
            s = s.TrimEnd('=');
            s = s.Replace('+', '-').Replace('/', '_');
            return s;
        }

        // --- Encoder matching encodeState in src/store/restaurant.js ---
        // Static, and takes the state to encode: PUT_Net needs to encode a state that was decoded from
        // a client's string, which has nothing to do with this system instance's own exportState.
        public static string EncodeStateForUrl(PUTState stateObj) {
            var tabs = stateObj.tabs ?? new List<PUTTab>();
            var cells = stateObj.gridCells ?? new List<PUTGridCell>();
            var wallEntries = stateObj.walls ?? new Dictionary<string,string>();
            int roomWidth = stateObj.roomWidth;
            int roomHeight = stateObj.roomHeight;

            // tab bit mapping
            var tabBitsMap = new Dictionary<string,int>();
            for (int i = 0; i < tabs.Count; ++i) tabBitsMap[tabs[i].id] = 1 << i;

            var maskFreq = new Dictionary<int,int>();
            foreach (var c in cells) {
                int mask = 0;
                if (c.tabIds != null) foreach (var id in c.tabIds) if (tabBitsMap.ContainsKey(id)) mask |= tabBitsMap[id];
                if (!maskFreq.ContainsKey(mask)) maskFreq[mask] = 0;
                maskFreq[mask]++;
            }
            int defaultTabMask = 0;
            foreach (var kv in maskFreq) if (kv.Value > (maskFreq.ContainsKey(defaultTabMask) ? maskFreq[defaultTabMask] : 0)) defaultTabMask = kv.Key;

            bool customTabs = !(tabs.Count == 3 && tabs[0].id == "complete" && tabs[0].label == "Preview" && tabs[1].id == "structure" && tabs[1].label == "Structure" && tabs[2].id == "main" && tabs[2].label == "Base");
            int flags = (customTabs ? 1 : 0) | 8; // bit3: optional owned-items section follows

            int xyIdxBits = Math.Max(1, (int)Math.Ceiling(Math.Log(roomWidth * roomHeight + 1, 2)));
            int xBits = Math.Max(1, (int)Math.Ceiling(Math.Log(roomWidth + 2, 2)));
            int yBits = Math.Max(1, (int)Math.Ceiling(Math.Log(roomHeight + 2, 2)));
            int applianceIdBits = stateObj.URLVersion == 1 ? 32 : 9;

            var w = new BitWriter();
            // Header bytes
            var headerBytes = new List<int> {
                roomWidth, roomHeight, stateObj.URLVersion, flags, defaultTabMask,
                cells.Count & 0xFF, (cells.Count >> 8) & 0xFF,
                wallEntries.Count & 0xFF, (wallEntries.Count >> 8) & 0xFF,
                xyIdxBits, xBits, yBits
            };
            foreach (var b in headerBytes) w.Write(b, 8);

            // Optional custom tabs
            if (customTabs) {
                w.Write(tabs.Count, 8);
                foreach (var tab in tabs) {
                    var id = tab.id ?? string.Empty;
                    var label = tab.label ?? string.Empty;
                    w.Write(id.Length, 8);
                    foreach (var c in id) w.Write((int)c, 8);
                    w.Write(label.Length, 8);
                    foreach (var c in label) w.Write((int)c, 8);
                }
            }

            // Cells
            foreach (var c in cells) {
                int tabMask = 0;
                if (c.tabIds != null) foreach (var id in c.tabIds) if (tabBitsMap.ContainsKey(id)) tabMask |= tabBitsMap[id];
                int rot = c.rotation;
                int extra = c.extraData;
                w.Write(c.x + c.y * roomWidth, xyIdxBits);
                // Write appliance id using wider 32-bit when URLVersion==1 so full GameIDs are preserved
                w.Write(c.applianceId, applianceIdBits);
                if (tabMask == defaultTabMask) {
                    w.Write(0, 1);
                } else {
                    w.Write(1, 1); w.Write(tabMask, Math.Max(1, tabs.Count));
                }
                if (rot == 0 && extra == 0) {
                    w.Write(0, 1);
                } else {
                    w.Write(1, 1); w.Write(rot, 3); w.Write(extra, 8);
                }
            }

            // Walls
            foreach (var kv in wallEntries) {
                var key = kv.Key; var type = kv.Value;
                var parts = key.Split(',');
                if (parts.Length < 3) continue;
                var orient = parts[0]; int wx = int.Parse(parts[1]); int wy = int.Parse(parts[2]);
                w.Write(wx, xBits);
                w.Write(wy, yBits);
                w.Write(orient == "v" ? 1 : 0, 1);
                int code = 1; if (type == "hatch") code = 2; else if (type == "door") code = 3;
                w.Write(code, 2);
            }

            // Labels
            var labels = stateObj.labels ?? new List<PUTLabel>();
            w.Write(labels.Count & 0xFF, 8);
            foreach (var lbl in labels) {
                int x2 = lbl.x2 ?? (lbl.x.HasValue ? lbl.x.Value * 2 : 0);
                int y2 = lbl.y2 ?? (lbl.y.HasValue ? lbl.y.Value * 2 : 0);
                var bytes = Encoding.UTF8.GetBytes(lbl.text ?? string.Empty);
                int len = Math.Min(255, bytes.Length);
                w.Write(x2 & 0xFF, 8); w.Write(y2 & 0xFF, 8); w.Write(len, 8);
                for (int i = 0; i < len; ++i) w.Write(bytes[i], 8);
                int lflags = 0; int? aX = null; int? aY = null;
                if (!string.IsNullOrEmpty(lbl.anchorIid) && cells.Count > 0) {
                    var found = cells.Find(cc => cc.iid == lbl.anchorIid);
                    if (found != null) { aX = found.x; aY = found.y; }
                }
                if (aX == null && lbl.anchorX.HasValue && lbl.anchorY.HasValue) { aX = lbl.anchorX; aY = lbl.anchorY; }
                if (aX != null && aY != null) lflags |= 2; else if (!string.IsNullOrEmpty(lbl.anchorIid)) lflags |= 1;
                w.Write(lflags, 8);
                if ((lflags & 1) != 0) {
                    var iidBytes = Encoding.UTF8.GetBytes(lbl.anchorIid ?? string.Empty);
                    int iidLen = Math.Min(255, iidBytes.Length);
                    w.Write(iidLen, 8);
                    for (int i = 0; i < iidLen; ++i) w.Write(iidBytes[i], 8);
                }
                if ((lflags & 2) != 0) {
                    w.Write(aX.Value & 0xFF, 8); w.Write(aY.Value & 0xFF, 8);
                }
            }

            // Per-cell additionalData lists (appended after labels for backward compat;
            // older decoders that stop after labels will simply ignore this section).
            var sgEntries = cells
                .Select((c, i) => new { c, i })
                .Where(x => x.c.additionalData != null && x.c.additionalData.Count > 0)
                .ToList();
            int sgCount = Math.Min(255, sgEntries.Count);
            w.Write(sgCount, 8);
            for (int si = 0; si < sgCount; si++)
            {
                var entry = sgEntries[si];
                w.Write(entry.i & 0xFF, 8);
                w.Write((entry.i >> 8) & 0xFF, 8);
                var items = entry.c.additionalData;
                int itemCount = Math.Min(255, items.Count);
                w.Write(itemCount, 8);
                for (int ii = 0; ii < itemCount; ii++)
                    w.Write(items[ii], 32);
            }

            // Per-cell ownership bits (optional trailing section, announced by flags bit3).
            // Writes whichever list is shorter (owned or not-owned) prefixed by an inverted
            // flag, so typical layouts (all owned, or all not owned) cost just 2 bytes.
            var ownedIdx = new List<int>();
            var notOwnedIdx = new List<int>();
            for (int ci = 0; ci < cells.Count; ci++)
            {
                if (cells[ci].owned) ownedIdx.Add(ci);
                else notOwnedIdx.Add(ci);
            }
            bool ownedInverted = ownedIdx.Count <= notOwnedIdx.Count;
            var ownedList = ownedInverted ? ownedIdx : notOwnedIdx;
            w.Write(ownedInverted ? 1 : 0, 8);
            if (ownedList.Count < 255)
                w.Write(ownedList.Count, 8);
            else
            {
                w.Write(255, 8);
                w.Write(ownedList.Count & 0xFF, 8);
                w.Write((ownedList.Count >> 8) & 0xFF, 8);
            }
            foreach (int idx in ownedList)
            {
                w.Write(idx & 0xFF, 8);
                w.Write((idx >> 8) & 0xFF, 8);
            }

            var packed = w.Finish();
            return Base64UrlEncode(packed);
        }

        // --- Bit reader and base64url decoder (mirror of writer/encoder above) ---
        private class BitReader {
            private readonly byte[] _bytes;
            private int _byteIdx = 0;
            private int _bitIdx  = 7;
            public bool IsEOF => _byteIdx >= _bytes.Length;
            public BitReader(byte[] bytes) { _bytes = bytes; }
            public int Read(int n) {
                int result = 0;
                for (int i = 0; i < n; i++) {
                    if (_byteIdx >= _bytes.Length) break;
                    int bit = (_bytes[_byteIdx] >> _bitIdx) & 1;
                    result = (result << 1) | bit;
                    if (--_bitIdx < 0) { _bitIdx = 7; _byteIdx++; }
                }
                return result;
            }
        }

        private static byte[] Base64UrlDecode(string s) {
            s = s.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4) { case 2: s += "=="; break; case 3: s += "="; break; }
            return Convert.FromBase64String(s);
        }

        // Sane ceilings for a decoded design, and why they are needed:
        //   * the packed format's counts are 16-bit, and BitReader returns zeros once the bytes have run
        //     out instead of saying so (see Read above), so a design can *claim* far more than it holds -
        //     about 30 characters of state is enough to claim 65535 cells;
        //   * an import then walks every one of them (matching, pairing, chairs, eviction), so a hostile
        //     design that is well inside MaxStateLength can still cost the host seconds of work and a lot
        //     of memory.
        // The largest rooms in the game hold a few hundred cells, so these ceilings are generous.
        internal const int MaxDecodeCells  = 4096;
        internal const int MaxDecodeWalls  = 4096;
        internal const int MaxDecodeTabs   = 32;   // tab ids travel as a bitmask, so more than 32 cannot work
        internal const int MaxDecodeLabels = 255;  // the label count travels in a single byte
        internal const int MaxRoomSide     = 255;  // room width and height each travel in a single header byte

        /// Decode a design string.  The string is somebody else's input - another player's game, or a
        /// picture that landed on this machine's clipboard from Discord or a browser - so every number it
        /// carries is checked before it is used: the room size is used as a divisor further down, the grid
        /// indices are checked against the room, declared counts are capped, and every loop stops as soon
        /// as the bytes run out rather than inventing entries from nothing.  A design that fails any of
        /// this returns null, which is the "could not read the design" message the callers already have.
        /// The format itself is unchanged: this is still the decoder matching encodeState in
        /// src/store/restaurant.js, just with the numbers it reads looked at before they are used.
        public static PUTState DecodeStateFromUrl(string encoded) {
            var bytes = Base64UrlDecode(encoded);
            var r     = new BitReader(bytes);
            var state = new PUTState();

            // Header bytes
            int roomWidth      = r.Read(8);
            int roomHeight     = r.Read(8);
            int urlVersion     = r.Read(8);
            int flags          = r.Read(8);
            int defaultTabMask = r.Read(8);
            int cellCountLo    = r.Read(8);
            int cellCountHi    = r.Read(8);
            int wallCountLo    = r.Read(8);
            int wallCountHi    = r.Read(8);
            int xyIdxBits      = r.Read(8);
            int xBits          = r.Read(8);
            int yBits          = r.Read(8);

            int cellCount       = cellCountLo | (cellCountHi << 8);
            int wallCount       = wallCountLo | (wallCountHi << 8);
            bool customTabs     = (flags & 1) != 0;
            int applianceIdBits = urlVersion == 1 ? 32 : 9;

            // The header is checked before anything uses it.  roomWidth in particular is a divisor in the
            // cell loop below, so a zero there is a DivideByZeroException waiting to happen rather than a
            // strange room.  The bit widths are capped to something a real room needs (a 255x255 grid
            // needs 16), because they come from the same untrusted bytes and are read that many bits per
            // cell otherwise.
            if (roomWidth <= 0 || roomHeight <= 0)
            {
                PlateUpTool_Integration.TWarn("PUT_Exporter: refusing a design with a " +
                    roomWidth + "x" + roomHeight + " room size.");
                return null;
            }
            if (xyIdxBits < 1 || xyIdxBits > 24 || xBits < 1 || xBits > 24 || yBits < 1 || yBits > 24)
            {
                PlateUpTool_Integration.TWarn("PUT_Exporter: refusing a design with unusable bit widths (" +
                    xyIdxBits + "/" + xBits + "/" + yBits + ").");
                return null;
            }
            if (cellCount > MaxDecodeCells || wallCount > MaxDecodeWalls)
            {
                PlateUpTool_Integration.TWarn("PUT_Exporter: refusing a design claiming " + cellCount +
                    " cells and " + wallCount + " walls.");
                return null;
            }
            // Only versions this mod knows how to read.  An unknown version is reported rather than
            // quietly decoded the wrong way round.
            if (urlVersion != 0 && urlVersion != 1)
            {
                PlateUpTool_Integration.TWarn("PUT_Exporter: design is URL format version " + urlVersion +
                    ", which this PlateUpTool cannot read.");
                return null;
            }

            state.roomWidth  = roomWidth;
            state.roomHeight = roomHeight;
            state.URLVersion = urlVersion;

            // Tabs
            List<PUTTab> tabs;
            if (customTabs) {
                // Tab ids are a bitmask on every cell, so a design claiming more than 32 of them is not a
                // design this format can express.  The loop also stops when the bytes run out.
                int tabCount = r.Read(8);
                if (tabCount > MaxDecodeTabs)
                {
                    PlateUpTool_Integration.TWarn("PUT_Exporter: refusing a design claiming " + tabCount + " tabs.");
                    return null;
                }
                tabs = new List<PUTTab>();
                for (int i = 0; i < tabCount && !r.IsEOF; i++) {
                    int idLen = r.Read(8);
                    var idChars = new char[idLen];
                    for (int j = 0; j < idLen && !r.IsEOF; j++) idChars[j] = (char)r.Read(8);
                    int labelLen = r.Read(8);
                    var labelChars = new char[labelLen];
                    for (int j = 0; j < labelLen && !r.IsEOF; j++) labelChars[j] = (char)r.Read(8);
                    tabs.Add(new PUTTab(new string(idChars), new string(labelChars)));
                }
            } else {
                tabs = new List<PUTTab> { new PUTTab("complete","Preview"), new PUTTab("structure","Structure"), new PUTTab("main","Base") };
            }
            state.tabs = tabs;

            // Cells
            state.gridCells = new List<PUTGridCell>();
            // !r.IsEOF is the important part: past the end of the payload the bit reader hands back zeros
            // rather than an error, so without it the loop below would happily invent thousands of cells.
            for (int ci = 0; ci < cellCount && !r.IsEOF; ci++) {
                int xyIdx = r.Read(xyIdxBits);
                // A cell that does not point at a real square of this room is a malformed design, and
                // refusing it here is what keeps the import's own maths (and its pairing lists) bounded.
                if (xyIdx < 0 || xyIdx >= roomWidth * roomHeight)
                {
                    PlateUpTool_Integration.TWarn("PUT_Exporter: refusing a design that points at cell " + xyIdx +
                        " of a " + roomWidth + "x" + roomHeight + " room.");
                    return null;
                }
                int x = xyIdx % roomWidth;
                int y = xyIdx / roomWidth;
                int appId = r.Read(applianceIdBits); // 32-bit read preserves two's-complement sign
                int tabMask = r.Read(1) == 0 ? defaultTabMask : r.Read(Math.Max(1, tabs.Count));
                int rot = 0, extra = 0;
                if (r.Read(1) != 0) { rot = r.Read(3); extra = r.Read(8); }
                var tabIds = new List<string>();
                for (int i = 0; i < tabs.Count; i++)
                    if ((tabMask & (1 << i)) != 0) tabIds.Add(tabs[i].id);
                state.gridCells.Add(new PUTGridCell { x = x, y = y, applianceId = appId, rotation = rot, extraData = extra, tabIds = tabIds });
            }

            // Walls
            state.walls = new Dictionary<string,string>();
            for (int wi = 0; wi < wallCount && !r.IsEOF; wi++) {
                int wx = r.Read(xBits);
                int wy = r.Read(yBits);
                // One square past the last row/column is allowed on purpose: horizontal walls are stored
                // on the line *after* the row they border (see AddWall in the export), so a real design
                // legitimately has wy == roomHeight.  Anything further out is not a wall of this room.
                if (wx < 0 || wx > roomWidth || wy < 0 || wy > roomHeight)
                {
                    PlateUpTool_Integration.TWarn("PUT_Exporter: refusing a design with a wall at (" + wx + "," + wy +
                        ") outside a " + roomWidth + "x" + roomHeight + " room.");
                    return null;
                }
                string orient = r.Read(1) == 1 ? "v" : "h";
                int code = r.Read(2);
                string type = code == 2 ? "hatch" : code == 3 ? "door" : "wall";
                state.walls[$"{orient},{wx},{wy}"] = type;
            }

            // Labels
            state.labels = new List<PUTLabel>();
            int labelCount = r.Read(8);   // 8 bits, so at most 255 even in a hostile design
            for (int li = 0; li < labelCount && !r.IsEOF; li++) {
                int lx2 = r.Read(8); int ly2 = r.Read(8);
                int textLen = r.Read(8);
                var textBytes = new byte[textLen];
                for (int i = 0; i < textLen && !r.IsEOF; i++) textBytes[i] = (byte)r.Read(8);
                int lflags = r.Read(8);
                string anchorIid = null; int? anchorX = null, anchorY = null;
                if ((lflags & 1) != 0) {
                    int iidLen = r.Read(8);
                    var iidBytes = new byte[iidLen];
                    for (int i = 0; i < iidLen && !r.IsEOF; i++) iidBytes[i] = (byte)r.Read(8);
                    anchorIid = Encoding.UTF8.GetString(iidBytes);
                }
                if ((lflags & 2) != 0) { anchorX = r.Read(8); anchorY = r.Read(8); }
                state.labels.Add(new PUTLabel { x2 = lx2, y2 = ly2, text = Encoding.UTF8.GetString(textBytes), anchorIid = anchorIid, anchorX = anchorX, anchorY = anchorY });
            }

            // Per-cell additionalData lists (optional trailing section — backward-compat)
            try
            {
                if (!r.IsEOF)
                {
                    int sgCount = r.Read(8);
                    for (int si = 0; si < sgCount && !r.IsEOF; si++)
                    {
                        int idxLo   = r.Read(8);
                        int idxHi   = r.Read(8);
                        int cellIdx = idxLo | (idxHi << 8);
                        int itemCount = r.Read(8);
                        var items = new List<int>();
                        for (int ii = 0; ii < itemCount && !r.IsEOF; ii++)
                            items.Add(r.Read(32));
                        if (cellIdx < state.gridCells.Count)
                            state.gridCells[cellIdx].additionalData = items;
                    }
                }
            }
            catch { /* ignore malformed trailing SG data */ }

            // Per-cell ownership bits (optional trailing section, announced by flags bit3).
            // Legacy designs without the flag simply decode with owned = false for all cells.
            try
            {
                if ((flags & 8) != 0 && !r.IsEOF)
                {
                    bool inv  = (r.Read(8) & 1) != 0;
                    int n     = r.Read(8);
                    if (n == 255) n = r.Read(8) | (r.Read(8) << 8);
                    var listed = new HashSet<int>();
                    for (int oi = 0; oi < n && !r.IsEOF; oi++)
                        listed.Add(r.Read(8) | (r.Read(8) << 8));
                    for (int ci = 0; ci < state.gridCells.Count; ci++)
                    {
                        bool isListed = listed.Contains(ci);
                        state.gridCells[ci].owned = inv ? isListed : !isListed;
                    }
                }
            }
            catch { /* ignore malformed trailing owned section */ }

            return state;
        }
        // ======================================================================================================================
        // Above code all produced by AI to represent the state object maintained in the JavaScript web based tool
        // ======================================================================================================================
        // internal, not private: PUT_Net (the client<->host pipe) has to reach the one instance that
        // belongs to the running world, and has to say which export site the URL is for.
        internal static PUT_Exporter _instance;
        internal static int ExportOption = OptionPublic;

        // The three export sites this mod knows about, and the only values ExportOption is ever allowed
        // to hold.  Numbers rather than strings so a request from another machine can name one of them,
        // and so BuildSafeUrl can refuse anything that is not one of them.
        internal const int OptionPublic   = 1;   // the public GitHub Pages site
        internal const int OptionLocalhost = 2;  // a localhost dev server (debug builds only)
        internal const int OptionDev      = 3;   // the /dev/ build of the public site

        internal static bool IsKnownOption(int option)
        {
            return option == OptionPublic || option == OptionLocalhost || option == OptionDev;
        }

        // ---- who asked (PUT_Net) -------------------------------------------------------------
        // Everything below is single-flight, exactly like the existing ExportOption / ImportStage
        // statics already are: one export or import at a time, and this says whether the answer is for
        // the machine we are running on (0) or for a client that asked over the network (its
        // InputSourceIdentifier).  ActiveRequesterId is echoed straight back to the sender, so 0 also
        // means "do not send anything anywhere, just do it here".
        internal static int ActiveRequesterId = 0;

        // The number the client put in the request we are working on, echoed back in every reply about it
        // (see PUT_Net.HandleReply).  0 while nothing is in flight, which no client request can ever match
        // because PUT_Net.Send hands out numbers at least 1.
        internal static int ActiveReplyToken = 0;

        // Import state a client sent us, for the import that is about to run.  Null for a host-local
        // import (which reads this machine's clipboard instead) and once it has been consumed.
        internal static string PendingImportState = null;

        // ---- one request at a time (PUT_NetSystem asks IsBusy before starting another) -------
        // An export walks the room over several frames and an import runs as a stage machine, so "busy"
        // lasts longer than the call that asked for it.  Without this a client's request could steal an
        // export the host started for itself - the host's own design landing on the client's screen and
        // the host's button silently doing nothing.
        private static bool RequestInProgress = false;
        private static float RequestStartedAt = 0f;

        // If a request ever ends without reaching FinishRequest (an export interrupted by leaving the
        // kitchen, say) this is how long we hold everybody else out before assuming the worst and clearing
        // it ourselves, so the mod cannot lock itself up.
        private const float RequestStallSeconds = 20f;

        /// True while an export or import is still running.  Self-healing: a request that has been "in
        /// progress" for longer than any real one takes is treated as finished.
        internal static bool IsBusy()
        {
            if (!RequestInProgress) return false;
            if (UnityEngine.Time.realtimeSinceStartup - RequestStartedAt >= RequestStallSeconds)
            {
                PlateUpTool_Integration.TWarn("PUT_Exporter: a request has been running for over " +
                    RequestStallSeconds + "s - treating it as finished.");
                // An import runs as a stage machine, so a stalled one is also holding ImportStage open,
                // which would block every later import as well.  Put both back to idle.
                ImportStage = STAGE0_IDLE;
                FinishRequest();
                return false;
            }
            return true;
        }

        private static void MarkBusy()
        {
            RequestInProgress = true;
            RequestStartedAt = UnityEngine.Time.realtimeSinceStartup;
        }

        /// Entry point used by the menu (requesterId 0) and by PUT_NetSystem on the host.
        /// replyToken is the number the client wants echoed back; 0 means "this machine asked itself".
        internal static void RequestExport(int option, int requesterId, int replyToken)
        {
            if (!IsKnownOption(option)) option = OptionPublic;
            if (IsBusy()) { SayBusy(); return; }

            MarkBusy();
            ActiveRequesterId = requesterId;
            ActiveReplyToken = replyToken;
            if (_instance == null) { NotReady(); FinishRequest(); return; }
            _instance.ExportDesign(option);
        }

        /// state == null means "read this machine's clipboard", which is what a host does for itself.
        internal static void RequestImport(string state, int requesterId, int replyToken)
        {
            if (IsBusy()) { SayBusy(); return; }

            MarkBusy();
            ActiveRequesterId = requesterId;
            ActiveReplyToken = replyToken;
            PendingImportState = state;
            if (_instance == null) { NotReady(); FinishRequest(); return; }
            _instance.ImportDesign();
        }

        /// The host's diagnostic dump.  It shares the "who asked" statics above with exports and imports,
        /// so it waits its turn as well: a dump started on the host while a client's export was still
        /// running would blank those statics mid-export and the finished design would open in the host's
        /// own browser instead of the client's.
        internal static void RequestDump()
        {
            if (IsBusy()) { SayBusy(); return; }
            ActiveRequesterId = 0;      // a dump answers nobody but this machine
            ActiveReplyToken = 0;
            if (_instance == null) { PUT_Menu.ShowMessage("PlateUpTool is not ready yet."); return; }
            _instance.DumpDataDesign();
        }

        private static void NotReady() { PUT_Menu.ShowMessage("PlateUpTool is not ready yet."); }
        private static void SayBusy() { PUT_Menu.ShowMessage("Still working on the last design - please try again in a moment."); }

        /// The site a finished state is opened at (the same three options the menu has always offered).
        /// Private: nothing outside this class should build a URL by hand any more - use BuildSafeUrl.
        private static string BuildUrl(string stateString, int option)
        {
            if (option == OptionLocalhost) return "http://localhost:5173/#state=" + stateString;
            if (option == OptionDev) return "https://eddy0612.github.io/PlateUpTool/dev/#state=" + stateString;
            return "https://eddy0612.github.io/PlateUpTool/#state=" + stateString;
        }

        /// The start of each allowed URL, in option order.  Used to double check the string BuildUrl made.
        private static string UrlPrefix(int option)
        {
            if (option == OptionLocalhost) return "http://localhost:5173/#state=";
            if (option == OptionDev) return "https://eddy0612.github.io/PlateUpTool/dev/#state=";
            return "https://eddy0612.github.io/PlateUpTool/#state=";
        }

        /// Is this string a PlateUpTool state, and nothing else?
        ///
        /// The state is base64url, so it can only ever hold letters, digits, '-' and '_'.  Checking that
        /// (and the length) is what makes the URL safe to hand to a browser: with those characters only, a
        /// state can no longer carry a second path segment, a query, another '#', a space or a scheme, so
        /// the URL below is exactly the three sites above with a design glued on the end.
        internal static bool IsSafeStateString(string state)
        {
            if (string.IsNullOrEmpty(state)) return false;
            if (state.Length > PUT_Net.MaxStateLength) return false;

            for (int i = 0; i < state.Length; i++)
            {
                char c = state[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                          || c == '-' || c == '_';
                if (!ok) return false;
            }
            return true;
        }

        /// The only way this mod builds a URL, and the only URL it will open: a fixed prefix chosen by a
        /// known option, plus a state that has been checked character by character.  Returns null when
        /// either is wrong, so the caller opens nothing rather than something it did not write itself.
        ///
        /// This is what makes the host->client export safe: the host sends the state string and every
        /// machine decides for itself which of these three sites to open.
        internal static string BuildSafeUrl(string state, int option)
        {
            if (!IsKnownOption(option)) return null;
            if (!IsSafeStateString(state)) return null;

            string url = BuildUrl(state, option);

            // Belt and braces: the checks above already guarantee this, so failing here means the prefix
            // table and the builder have somehow drifted apart - worth refusing outright if they ever do.
            // The only thing that can follow a prefix is the state, and IsSafeStateString has already said
            // what that may contain, so the result cannot be any URL but these three.
            string prefix = UrlPrefix(option);
            if (!url.StartsWith(prefix)) return null;
            if (url.Length != prefix.Length + state.Length) return null;

            return url;
        }

        /// A request has finished (successfully or not): forget who asked and any state they sent, so a
        /// later host-local export/import cannot pick up somebody else's left-overs.
        private static void FinishRequest()
        {
            ActiveRequesterId = 0;
            ActiveReplyToken = 0;
            RequestInProgress = false;
            PendingImportState = null;
        }

        // Cached import state between stages
        private List<ImportPairing> cachedPairings = null;
        private List<PUTGridCell> cachedImportedChairs = null;
        private List<GameAppliance> cachedGameAppliances = null;
        private List<Vector3> cachedEmptyCells = null;
        private PUTState cachedImportedState = null;
        // Cached SPerformTableUpdate singleton entity to detect changes
        private Entity cachedSPerformTableUpdateEntity = Entity.Null;

        static int STAGE0_IDLE = 0;
        static int STAGE1_WAITTOSTART = 1;
        static int STAGE2_WAITONTABLES = 2;
        static int STAGE3_GIVECHANCETOFIXUP = 3;
        static int STAGE3_GIVECHANCETOFIXUP_2 = 333;
        static int STAGE4_WAITONCHAIRS = 4;
        private static int ImportStage = STAGE0_IDLE;

        // DumpData menu toggle is handled in the menu implementation
        [StructLayout(LayoutKind.Sequential, Size = 1)]
        protected struct PUT_DummyComponent : IComponentData, IModComponent
        {
        }

        [StructLayout(LayoutKind.Sequential, Size = 1)]
        protected struct PUT_DummyComponentImport : IComponentData, IModComponent
        {
        }

        [StructLayout(LayoutKind.Sequential, Size = 1)]
        protected struct PUT_DumpComponent : IComponentData, IModComponent
        {
        }

        protected override void Initialise()
        {
            base.Initialise();
            _instance = this;
        }

        public void ExportDesign(int option)
        {
            PlateUpTool_Integration.TDbg("ExportDesign called.");

            // Ensure we are in the Kitchen mode
            if (!(GameInfo.CurrentScene == SceneType.Kitchen))
            {
                PlateUpTool_Integration.TDbg("Not in kitchen mode so doing nothing");
                // Say why first (PUT_Net forwards this to whichever client asked), then forget who asked.
                UserFeedback("Must be in a restaurant to export");
                FinishRequest();
                return;
            }
            PlateUpTool_Integration.TDbg("In kitchen mode so continuing");
            ExportOption = option;
            _instance?.GetOrCreate<PUT_DummyComponent>();
        }

        // Trigger DumpData flow
        public void DumpDataDesign()
        {
            PlateUpTool_Integration.TDbg("DumpDataDesign called.");
            _instance?.GetOrCreate<PUT_DumpComponent>();
            UserFeedback("Info written to player.log");
        }

        public void ImportDesign()
        {
            PlateUpTool_Integration.TDbg("ImportDesign called.");

            // We cannot reimport whilst an import is already going on
            // A refusal below has to drop PendingImportState too, otherwise a client's design could be
            // picked up by a completely separate import that happens later.
            if (ImportStage != STAGE0_IDLE)
            {
                PlateUpTool_Integration.TDbg("Already at import stage " + ImportStage + " - aborting");
                // Say why first (PUT_Net forwards this to whichever client asked), then forget who asked
                // and drop the design they sent us.
                UserFeedback("Please let the previous import complete first");
                FinishRequest();
                return;
            }

            // Ensure we are in the Kitchen mode
            if (!(GameInfo.CurrentScene == SceneType.Kitchen))
            {
                PlateUpTool_Integration.TDbg("Not in kitchen mode so doing nothing");
                UserFeedback("Must be in a restaurant to be able to import");
                FinishRequest();
                return;
            }
            PlateUpTool_Integration.TDbg("In kitchen mode so continuing");

            // Ensure we are in prep mode
            if (!(GameInfo.IsPreparationTime))
            {
                PlateUpTool_Integration.TDbg("Not in prep mode, doing nothing");
                UserFeedback("Must be in prepare mode to be able to import");
                FinishRequest();   // drops PendingImportState too
                return;
            }
            PlateUpTool_Integration.TDbg("In prep mode so continuing");
            ImportStage = STAGE1_WAITTOSTART;

            _instance?.GetOrCreate<PUT_DummyComponentImport>();
        }

        protected override void OnUpdate()
        {
            if (TryGetSingletonEntity<PUT_DummyComponent>(out var value))
            {
                PlateUpTool_Integration.TDbg("OnUpdate called - found object");
                ReallyExport();
                base.EntityManager.DestroyEntity(value);
            }
            if (TryGetSingletonEntity<PUT_DummyComponentImport>(out var value2))
            {
                PlateUpTool_Integration.TDbg("OnUpdate called - found object2");

                // Is there a SPerformTableUpdate singleton existing - if so we usually don't want to change anything until it's gone.
                // However, only defer if the singleton entity is the same as the one we previously observed. If the singleton
                // entity is different (indicating a new/changed update run), cache it and allow this OnUpdate to proceed.
                try
                {
                    if (TryGetSingletonEntity<SPerformTableUpdate>(out var stEntity))
                    {
                        if (cachedSPerformTableUpdateEntity != Entity.Null && cachedSPerformTableUpdateEntity == stEntity)
                        {
                            PlateUpTool_Integration.TDbg("SPerformTableUpdate found (same as cached) - deferring to next OnUpdate");
                            return;
                        }
                        else
                        {
                            cachedSPerformTableUpdateEntity = stEntity;
                            PlateUpTool_Integration.TDbg("SPerformTableUpdate singleton is new/different - caching " + stEntity.ToString() + " and allowing proceed");
                            // allow proceeding for this new singleton
                        }
                    }
                    else
                    {
                        // No singleton currently; clear cached marker so future singletons are recognized
                        if (cachedSPerformTableUpdateEntity != Entity.Null)
                        {
                            PlateUpTool_Integration.TDbg("SPerformTableUpdate singleton cleared; resetting cache");
                            cachedSPerformTableUpdateEntity = Entity.Null;
                        }
                    }
                }
                catch (Exception ex)
                {
                    UserFeedback("Unexpected error checkinjg singleton");
                    PlateUpTool_Integration.TDbg("Error while checking SPerformTableUpdate singleton: " + ex.Message);
                }

                // When we get here we know there is no Singleton at the moment
                PlateUpTool_Integration.TDbg("Handing stage " + ImportStage + " appropriately:");
                int EntryStage = ImportStage;
                if (EntryStage == STAGE1_WAITTOSTART) {
                    if (ReallyImportStage1()) {

                        // A true response means we gave up for some reason, so abandon this import
                        PlateUpTool_Integration.TDbg("Failed at stage 1, abandoning");
                        base.EntityManager.DestroyEntity(value2);
                        ImportStage = STAGE0_IDLE;
                        FinishRequest();
                    }

                } else if (EntryStage == STAGE2_WAITONTABLES) {
                    // Give it a complete loop through to sort out residual ghostchairs
                    ImportStage = STAGE3_GIVECHANCETOFIXUP;

                } else if (EntryStage == STAGE3_GIVECHANCETOFIXUP) {
                    // Give it another complete loop through to sort out residual ghostchairs
                    ImportStage = STAGE3_GIVECHANCETOFIXUP_2;

                } else if (EntryStage == STAGE3_GIVECHANCETOFIXUP_2) {
                    if (ReallyImportStage2()) {

                        // A true response means we gave up for some reason, so abandon this import
                        PlateUpTool_Integration.TDbg("Failed at import stage 2, abandoning");
                        base.EntityManager.DestroyEntity(value2);
                        ImportStage = STAGE0_IDLE;
                        FinishRequest();
                    }

                } else if (EntryStage == STAGE4_WAITONCHAIRS) {

                    // Clean up cached info
                    try
                    {
                        cachedPairings = null;
                        cachedImportedChairs = null;
                        cachedGameAppliances = null;
                        cachedEmptyCells = null;
                        cachedImportedState = null;
                        PlateUpTool_Integration.TDbg("Cleared cached import data");
                    }
                    catch { }

                    // Getting to stage 4 means the import worked: say so (which PUT_Net forwards to the
                    // client that asked), then forget who asked.
                    base.EntityManager.DestroyEntity(value2);
                    ImportStage = STAGE0_IDLE;
                    UserFeedback("Import finished");
                    FinishRequest();

                } else {

                    // Now create a SPerformTableUpdate singleton to force table updates
                    PlateUpTool_Integration.TDbg("SPerformTableUpdate created");
                }
            }

            if (TryGetSingletonEntity<PUT_DumpComponent>(out var value3))
            {
                PlateUpTool_Integration.TDbg("OnUpdate called - found dump object3");
                ReallyDump();
                base.EntityManager.DestroyEntity(value3);
            }
        }

        // ===================================================================================================
        // Export logic
        // ===================================================================================================
        protected void ReallyExport()
        {
            // Get room dimensions and save them away in the export state
            Bounds bounds = base.Bounds;
            int height = (int)(bounds.max.z - bounds.min.z + 1f);
            int width = (int)(bounds.max.x - bounds.min.x + 1f);
            PlateUpTool_Integration.TDbg("Screen size: " + width + " x " + height);
            SetURLVersion(1);
            SetRoomSize(width, height);
            ClearCells();
            ClearWalls();

            // Enumerate through the grid and work out the appliance and wall states
            for (float roomH = bounds.max.z; roomH >= bounds.min.z; roomH -= 1f)
            {
                // InAttribute webapp, y=0 is top row and increases going down, but in the game world z=0 is bottom row and increases going up, so we flip the y coordinate here to match the webapp orientation
                int yPos = 0 - (int)(roomH - bounds.max.z);

                for (float roomW = bounds.min.x; roomW <= bounds.max.x; roomW += 1f)
                {
                    int xPos = (int)(roomW - bounds.min.x);
                    PlateUpTool_Integration.TDbg("Looking at grid (" + roomW + ", " + roomH + ") == (" + xPos + "," + yPos + ")");

                    // Look at the location in question and see whats primarily occupying it (if anything)
                    // Note I believe this is always an appliance - some things can share the same square such
                    // as wall art or decorations but I dont care about those for the purposes of the tool.
                    Vector3 gridPos = new Vector3(roomW, 0f, roomH);
                    Entity primaryOccupant = TileManager.GetOccupant(gridPos, OccupancyLayer.Default);

                    PlateUpTool_Integration.TDbg("Found: " + (primaryOccupant != Entity.Null ? primaryOccupant.ToString() : "nothing"));
                    if (primaryOccupant != Entity.Null)
                    {
                        CAppliance appliance;
                        CPosition position;
                        bool applResult = base.EntityManager.RequireComponent<CAppliance>(primaryOccupant, out appliance);
                        bool posnResult = base.EntityManager.RequireComponent<CPosition>(primaryOccupant, out position);
                        int forceAction = 0;
                        int forceExtraData = 0;
                        List<int> forceAdditionalData = null;


                        // ===================================================================================
                        // Special case for certain appliances vvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvvv
                        // ===================================================================================

                        // -----------------------------------------------------------------------------------
                        // Ghost chairs - these are the chairs around a table which can be either enabled
                        // or disabled. In addition a chair might be unreachable - we dont want to include
                        // any which are not enabled / unreachable, leaving us with the ones actually in use
                        // -----------------------------------------------------------------------------------
                        if (base.EntityManager.HasComponent<CApplianceGhostChair>(primaryOccupant))
                        {
                            PlateUpTool_Integration.TDbg("Ghost Chair!!!");
                            var chairComponent = base.EntityManager.GetComponentData<CApplianceGhostChair>(primaryOccupant);

                            if (chairComponent.IsDisabled)
                            {
                                PlateUpTool_Integration.TDbg("Disabled Chair!!!");
                                forceAction = -1; // Ignore chair
                            }
                            if (!chairComponent.IsPathable)
                            {
                                PlateUpTool_Integration.TDbg("Not pathable Chair!!!");
                                forceAction = -1; // Ignore chair
                            }
                        }

                        // -----------------------------------------------------------------------------------
                        // ExtraData handling:
                        // -----------------------------------------------------------------------------------
                        // We use extraData to help identify alternatives for things like rotating grabbers,
                        // icecream. We cannot do things based off ID for example as there are mods which also
                        // provide rotating grabbers. Therefore try to do things based on component data,
                        // assuming we never have an item with two things that drive alternatives (we do have
                        // additionalData if we ever need it).
                        // WARNING: The same order of priority needs to be mirrored into the FixUpAppliance,
                        // ReallyExport and ScanGameGrid routines. Search for "ExtraData handling" to find
                        // the places
                        // -----------------------------------------------------------------------------------

                        // Teleporters have a CConveyTeleport and set extraData == GroupID (their id)
                        if (base.EntityManager.HasComponent<CConveyTeleport>(primaryOccupant))
                        {
                            PlateUpTool_Integration.TDbg("CConveyTeleport so some form of teleporter");
                            var teleportData = base.EntityManager.GetComponentData<CConveyTeleport>(primaryOccupant);
                            PlateUpTool_Integration.TDbg("Group Id: " + teleportData.GroupID);
                            forceExtraData = teleportData.GroupID;
                        }

                        // Rotating grabbers have a CConveyPushRotatable component, and set extraData ==  Target
                        else if (base.EntityManager.HasComponent<CConveyPushRotatable>(primaryOccupant))
                        {
                            PlateUpTool_Integration.TDbg("CConveyPushRotatable so some form of corner grabber");
                            var rotateComponent = base.EntityManager.GetComponentData<CConveyPushRotatable>(primaryOccupant);
                            PlateUpTool_Integration.TDbg("Target Rotation: " + (int) rotateComponent.Target);
                            forceExtraData = (int) rotateComponent.Target;
                        }



                        // Icecream dispensers - these are represented as a CVariableProvider and have a variable
                        // variable (in this example, flavour) they are dispensing.
                        else if (base.EntityManager.HasComponent<CVariableProvider>(primaryOccupant))
                        {
                            PlateUpTool_Integration.TDbg("CVariableProvider - for example icecream");
                            var variableData = base.EntityManager.GetComponentData<CVariableProvider>(primaryOccupant);
                            PlateUpTool_Integration.TDbg("Variable Value: " + variableData.Current);
                            forceExtraData = variableData.Current;
                        }

                        // -----------------------------------------------------------------------------------
                        // AdditionalData handling:  In ReallyExport and also needed in ScanGameGrid during import
                        // -----------------------------------------------------------------------------------

                        // SmartGrabber - additional data is the list of things in the programmed requirement
                        if (base.EntityManager.HasComponent<CConveyPushItems>(primaryOccupant))
                        {
                            var sgData = base.EntityManager.GetComponentData<CConveyPushItems>(primaryOccupant);
                            PlateUpTool_Integration.TDbg("CConveyPushItems: GrabSpecificType=" + sgData.GrabSpecificType + " SpecificType=" + sgData.SpecificType);
                            KitchenData.ItemList il = sgData.SpecificComponents;
                            if (il.Count > 0)
                            {
                                forceAdditionalData = new List<int>();
                                for (int i = 0; i < il.Count; i++)
                                {
                                    forceAdditionalData.Add(il[i]);
                                    PlateUpTool_Integration.TDbg("Smart grabber item[" + i + "]: " + il[i]);
                                }
                            }
                        }

                        // Blueprint stores - Capture the stored appliance ID, whether it has been copied,
                        // and the price so they can be restored on import. Encoded as [ApplianceID, HasBeenCopied, Price]
                        if (base.EntityManager.HasComponent<CBlueprintStore>(primaryOccupant))
                        {
                            var bpData = base.EntityManager.GetComponentData<CBlueprintStore>(primaryOccupant);
                            PlateUpTool_Integration.TDbg("CBlueprintStore: ApplianceID=" + bpData.ApplianceID + " HasBeenCopied=" + bpData.HasBeenCopied + " Price=" + bpData.Price);
                            forceAdditionalData = new List<int> {
                                bpData.ApplianceID,
                                bpData.HasBeenCopied ? 1 : 0,
                                (int)bpData.Price
                            };
                        }

                        // Frozen prep stations (CItemProvider with Available > 0 and DefaultProvidedItem == 0) - Capture the provided item
                        // so it can be matched on import. Encoded as [ProvidedItem]
                        if (base.EntityManager.HasComponent<CItemProvider>(primaryOccupant))
                        {
                            var ipData = base.EntityManager.GetComponentData<CItemProvider>(primaryOccupant);
                            if (ipData.Available > 0 && ipData.DefaultProvidedItem == 0)
                            {
                                PlateUpTool_Integration.TDbg("CItemProvider: ProvidedItem=" + ipData.ProvidedItem + " Available=" + ipData.Available);
                                forceAdditionalData = new List<int> { ipData.ProvidedItem };
                            }
                        }

                        // Freezers (CItemHolder with a non-null HeldItem) - Capture the held item's ID
                        // (taken from the held entity's CItem component). Encoded as [HeldItemID]
                        // Only applied if nothing above has already claimed additionalData.
                        if (forceAdditionalData == null && TryGetHeldItemId(primaryOccupant, out int heldId))
                        {
                            PlateUpTool_Integration.TDbg("CItemHolder: HeldItem ID=" + heldId);
                            forceAdditionalData = new List<int> { heldId };
                        }

                        // ===================================================================================
                        // Special case for certain appliances -------------------------- ^^^^^^^^^^^^^^^^^^^^
                        // ===================================================================================

                        // For each appliance, we want to extract which way its pointing so we can honour
                        // that in the tool. The rotation is stored as an enum but we want to convert it to a
                        // number to pass to PUT, so convert it here
                        int rotation = OrientationToRotation(position.Rotation.ToOrientation());

                        // Log out some diagnostics to help with debugging any issues with the export
                        PlateUpTool_Integration.TDbg("-- " + applResult + " and " + posnResult);
                        PlateUpTool_Integration.TDbg("Appliance ID: " + appliance.ID.ToString());
                        PlateUpTool_Integration.TDbg("Appliance: " + appliance.ToString());
                        PlateUpTool_Integration.TDbg("Position: " + position.ToString() + " / " + rotation);
                        PlateUpTool_Integration.TDbg("Rotation: " + rotation);
                        PlateUpTool_Integration.TDbg("forceAction : " + forceAction);
                        PlateUpTool_Integration.TDbg("forceExtraData: " + forceExtraData);

                        if (forceAction != -1)
                        {
                            String applianceName = GetApplianceEnumName(appliance.ID);
                            int IDtoUse = appliance.ID;
                            if (forceAction != 0) IDtoUse = forceAction;

                            int convertedApplianceId = IDtoUse;

                            PlateUpTool_Integration.TDbg("Convert GameID: input=" + IDtoUse + " -> putId=" + convertedApplianceId);
                            if (convertedApplianceId == -1)
                            {
                                PlateUpTool_Integration.TDbg("Skipping AddCell: no PUT mapping for GameID " + IDtoUse + " (" + applianceName + ")");
                            }
                            else
                            {
                                PlateUpTool_Integration.TDbg("Adding: (" + xPos + "," + yPos + ") = " + applianceName + " which maps to " + convertedApplianceId + ", rot=" + rotation);
                                AddCell(xPos, yPos, convertedApplianceId, rotation, forceExtraData, new System.Collections.Generic.List<string> { "main" }, null, forceAdditionalData);
                            }
                        }
                    }  /* End of handling appliances */

                    // Debug info:
                    CLayoutRoomTile tile = TileManager.GetTile(gridPos);
                    PlateUpTool_Integration.TDbg("Room: " + tile.RoomID);
                    PlateUpTool_Integration.TDbg("Type: " + tile.Type.ToString());
                    PlateUpTool_Integration.TDbg("HasFeature: " + tile.HasFeature);

                    // If we arent at the right edge, look to the right to determine if there is a wall and if so what type (window/door/normal)
                    if (roomW < bounds.max.x)
                    {
                        Vector3 rightCell = gridPos + (Vector3)LayoutHelpers.Directions[3];
                        string featureToAdd = checkGridFeatures(gridPos, rightCell);
                        if (featureToAdd != null)
                        {
                            PlateUpTool_Integration.TDbg("Found feature between " + gridPos + " and " + rightCell + " of type " + featureToAdd);
                            AddWall('v', xPos + 1, yPos, featureToAdd);
                        }
                    }

                    // If we arent at the bottom, look below to determine if there is a wall and if so what type (window/door/normal)
                    if (roomH >= bounds.min.z)
                    {
                        Vector3 belowCell = gridPos + (Vector3)LayoutHelpers.Directions[1];
                        string featureToAdd = checkGridFeatures(gridPos, belowCell);
                        if (featureToAdd != null)
                        {
                            PlateUpTool_Integration.TDbg("Found feature between " + gridPos + " and " + belowCell + " of type " + featureToAdd);
                            // Special case - if we are looking at the bottom row and the feature is a wall, we can ignore it as PUT assumes
                            // there is always a wall at the bottom of the map and it causes confusion to have an extra one there which doesnt
                            // actually exist in the game world, but we do want the front door!
                            if (!(roomH == bounds.min.z && featureToAdd.Equals("wall"))) AddWall('h', xPos, yPos + 1, featureToAdd);
                        }
                    }
                }
            }
            string urlState = EncodeStateForUrl(exportState);

            // A design bigger than the pipe can carry is refused here, on the machine that made it,
            // instead of being shipped off for every other machine to reject.  The LENGTH is what goes in
            // the log and the message: a state string that huge is exactly the thing the log file should
            // not be filled with.
            if (urlState.Length > PUT_Net.MaxStateLength)
            {
                PlateUpTool_Integration.TWarn("Export finished, but the design encoded to " + urlState.Length +
                    " characters, which is more than this mod passes around (" + PUT_Net.MaxStateLength +
                    "), so nothing was sent or opened.");
                PUT_Net.NotifyRequester("That design is too large to open in PlateUpTool (" + urlState.Length +
                    " characters, limit " + PUT_Net.MaxStateLength + ").");
                FinishRequest();
                return;
            }

            PlateUpTool_Integration.TDbg("Finished, state for my app: " + urlState);

            // Hand the finished design to PUT_Net: on the host / single player it builds the URL and opens
            // the browser here, exactly as before; for a request that came from a client only the state
            // string goes back and that machine builds its own URL (a host must not choose what a client's
            // browser opens, so it no longer sends one).
            PUT_Net.ReplyExport(urlState);
            FinishRequest();
        }

        // ===================================================================================================
        // If the entity has a CItemHolder whose HeldItem is not Entity.Null, return the held item's
        // ID (from the held entity's CItem component). Returns false otherwise.
        private bool TryGetHeldItemId(Entity holder, out int itemId)
        {
            itemId = 0;
            var em = base.EntityManager;
            if (!em.HasComponent<CItemHolder>(holder)) return false;
            Entity held = em.GetComponentData<CItemHolder>(holder).HeldItem;
            if (held == Entity.Null || !em.Exists(held)) return false;
            if (!em.HasComponent<CItem>(held)) return false;
            itemId = em.GetComponentData<CItem>(held).ID;
            return true;
        }

        // Guards against recursing if a held item itself carries a CItemHolder
        private bool _dumpingHeldItem = false;

        // Dumps the components of a held item entity, indented beneath the HeldItem line of a CItemHolder.
        private void DumpHeldItemEntity(Entity held, int indentLevel, string prefix)
        {
            if (_dumpingHeldItem) return;
            if (held == Entity.Null) return;

            var em = base.EntityManager;
            string indent = new string(' ', (indentLevel + 1) * 4);
            if (!em.Exists(held)) { PlateUpTool_Integration.TDbg(prefix + indent + "(held entity no longer exists)"); return; }

            _dumpingHeldItem = true;
            try
            {
                var emType = typeof(EntityManager);
                foreach (var ct in em.GetComponentTypes(held))
                {
                    PlateUpTool_Integration.TDbg(prefix + indent + GetComponentTypeName(ct));
                    try
                    {
                        var managedType = GetManagedTypeFromComponentType(ct);
                        if (managedType == null || managedType.IsGenericType) continue; // skip buffers/unknowns
                        var method = emType.GetMethods().FirstOrDefault(m => m.Name == "GetComponentData" && m.IsGenericMethod && m.GetParameters().Length == 1);
                        if (method == null) continue;
                        object compObj = method.MakeGenericMethod(managedType).Invoke(em, new object[] { held });
                        DumpObjectFields(compObj, indentLevel + 2, prefix);
                    }
                    catch (Exception ex)
                    {
                        PlateUpTool_Integration.TDbg(prefix + indent + "    (failed to read held component: " + ex.Message + ")");
                    }
                }
            }
            finally { _dumpingHeldItem = false; }
        }

        // Dump data implementation: walk the room and log a tree of components per primary occupant
        // ===================================================================================================
        protected void ReallyDump()
        {
            Bounds bounds = base.Bounds;
            PlateUpTool_Integration.TDbg("DumpData: Screen bounds: " + bounds);

            for (float roomH = bounds.max.z; roomH >= bounds.min.z; roomH -= 1f)
            {
                int yPos = 0 - (int)(roomH - bounds.max.z);
                for (float roomW = bounds.min.x; roomW <= bounds.max.x; roomW += 1f)
                {
                    int xPos = (int)(roomW - bounds.min.x);
                    Vector3 gridPos = new Vector3(roomW, 0f, roomH);
                    //Entity primaryOccupant = TileManager.GetOccupant(gridPos, OccupancyLayer.Default);
                    Entity primaryOccupant = TileManager.GetPrimaryOccupant(gridPos); // So if square empty, show wall/light etc

                    string coordPrefix = "[" + xPos + "," + yPos + "] ";
                    PlateUpTool_Integration.TDbg(coordPrefix + "Looking at grid (" + roomW + ", " + roomH + ") == (" + xPos + "," + yPos + ")");
                    PlateUpTool_Integration.TDbg(coordPrefix + "Found: " + (primaryOccupant != Entity.Null ? primaryOccupant.ToString() : "nothing"));

                    if (primaryOccupant == Entity.Null)
                    {
                        PlateUpTool_Integration.TDbg(coordPrefix + "    (empty)");
                        continue;
                    }

                    // List component types attached to the entity
                    try
                    {
                        var compTypes = base.EntityManager.GetComponentTypes(primaryOccupant);
                        foreach (var ct in compTypes)
                        {
                            // Resolve a friendly component type name
                            string typeName = GetComponentTypeName(ct);
                            PlateUpTool_Integration.TDbg(coordPrefix + "    " + typeName);

                            // Try to dump managed component data if possible
                            try
                            {
                                var managedType = GetManagedTypeFromComponentType(ct);
                                if (managedType != null)
                                {
                                    PlateUpTool_Integration.TDbg(coordPrefix + "        managedType = " + (managedType.FullName ?? managedType.Name));

                                    // Determine if this is a DynamicBuffer<T> or an IBufferElementData element type
                                    Type elementType = null;
                                    bool isBuffer = false;
                                    try
                                    {
                                        if (managedType.IsGenericType)
                                        {
                                            var gd = managedType.GetGenericTypeDefinition();
                                            if (gd.FullName != null && gd.FullName.Contains("DynamicBuffer"))
                                            {
                                                elementType = managedType.GetGenericArguments()[0];
                                                isBuffer = true;
                                            }
                                        }
                                        if (!isBuffer)
                                        {
                                            // If the managed type itself implements IBufferElementData, it's an element type
                                            if (managedType.GetInterfaces().Any(i => i.Name == "IBufferElementData" || i.FullName == "Unity.Entities.IBufferElementData"))
                                            {
                                                elementType = managedType;
                                                isBuffer = true;
                                            }
                                        }
                                    }
                                    catch { }

                                    // CItemHolder needs its HeldItem entity expanded inline
                                    bool isItemHolder = managedType == typeof(CItemHolder);

                                    var emType = typeof(EntityManager);

                                    if (isBuffer && elementType != null)
                                    {
                                            // Prefer calling our generic helper DumpBufferElements<T> which uses GetBuffer<T> in a strongly-typed context
                                            try
                                            {
                                                var dm = this.GetType().GetMethod("DumpBufferElements", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                                if (dm != null)
                                                {
                                                    var gdm = dm.MakeGenericMethod(elementType);
                                                    gdm.Invoke(this, new object[] { primaryOccupant, coordPrefix });
                                                    // helper did the dump; continue to next component
                                                    continue;
                                                }
                                            }
                                            catch (Exception ex)
                                            {
                                                PlateUpTool_Integration.TDbg(coordPrefix + "        (DumpBufferElements reflection failed: " + ex.Message + ")");
                                            }

                                            // Use GetBuffer<elementType>(entity) (fallback)
                                        // First try to find GetBuffer<T>(Entity) on 'this' system (some code calls GetBuffer directly)
                                        MethodInfo getBufferMethod = null;
                                        var runtimeEmType = base.EntityManager.GetType();
                                        try
                                        {
                                            var thisType = this.GetType();
                                            Type search = thisType;
                                            while (search != null)
                                            {
                                                getBufferMethod = search.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                                    .FirstOrDefault(m => m.Name == "GetBuffer" && m.IsGenericMethod);
                                                if (getBufferMethod != null) break;
                                                search = search.BaseType;
                                            }
                                        }
                                        catch { }

                                        // If not found on the system, try EntityManager instance methods / extension methods as a fallback
                                        if (getBufferMethod == null)
                                        {
                                            try
                                            {
                                                getBufferMethod = runtimeEmType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                                    .FirstOrDefault(m => m.Name == "GetBuffer" && m.IsGenericMethod);
                                            }
                                            catch { }

                                            if (getBufferMethod == null)
                                            {
                                                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                                                {
                                                    Type[] types = null;
                                                    try { types = asm.GetTypes(); } catch { continue; }
                                                    foreach (var t in types)
                                                    {
                                                        try
                                                        {
                                                            var m = t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                                                                .FirstOrDefault(mm => mm.Name == "GetBuffer" && mm.IsGenericMethod);
                                                            if (m != null)
                                                            {
                                                                var ps = m.GetParameters();
                                                                if (ps.Length >= 1 && ps[0].ParameterType.IsAssignableFrom(runtimeEmType))
                                                                {
                                                                    getBufferMethod = m;
                                                                    break;
                                                                }
                                                            }
                                                        }
                                                        catch { }
                                                    }
                                                    if (getBufferMethod != null) break;
                                                }
                                            }
                                        }

                                        if (getBufferMethod != null)
                                        {
                                            try
                                            {
                                                var gb = getBufferMethod.MakeGenericMethod(elementType);
                                                object bufferObj = null;
                                                var ps = getBufferMethod.GetParameters();
                                                object[] args = null;
                                                if (getBufferMethod.IsStatic)
                                                {
                                                    // Determine whether the static method expects SystemBase (this) or EntityManager as first arg
                                                    var thisType = this.GetType();
                                                    Type firstParam = ps.Length > 0 ? ps[0].ParameterType : null;
                                                    bool firstAcceptsThis = firstParam != null && firstParam.IsAssignableFrom(thisType);
                                                    bool firstAcceptsEm = firstParam != null && firstParam.IsAssignableFrom(runtimeEmType);

                                                    if (ps.Length >= 2)
                                                    {
                                                        if (firstAcceptsThis)
                                                            args = new object[] { this, primaryOccupant };
                                                        else if (firstAcceptsEm)
                                                            args = new object[] { base.EntityManager, primaryOccupant };
                                                    }
                                                    else if (ps.Length == 1)
                                                    {
                                                        if (firstAcceptsThis)
                                                            args = new object[] { this };
                                                        else if (firstAcceptsEm)
                                                            args = new object[] { base.EntityManager };
                                                    }

                                                    // Fallback: try sensible combos
                                                    if (args == null)
                                                    {
                                                        var tried = new List<Exception>();
                                                        try
                                                        {
                                                            args = new object[] { base.EntityManager, primaryOccupant };
                                                            bufferObj = gb.Invoke(null, args);
                                                        }
                                                        catch (Exception ex1)
                                                        {
                                                            tried.Add(ex1);
                                                            try
                                                            {
                                                                args = new object[] { this, primaryOccupant };
                                                                bufferObj = gb.Invoke(null, args);
                                                            }
                                                            catch (Exception ex2)
                                                            {
                                                                tried.Add(ex2);
                                                                throw new AggregateException("Failed invocation attempts", tried);
                                                            }
                                                        }
                                                    }
                                                    else
                                                    {
                                                        bufferObj = gb.Invoke(null, args);
                                                    }
                                                }
                                                else
                                                {
                                                    // Instance method: invoke on the declaring type instance (could be SystemBase or EntityManager)
                                                    var declaring = getBufferMethod.DeclaringType;
                                                    if (declaring != null && declaring.IsAssignableFrom(this.GetType()))
                                                    {
                                                        args = new object[] { primaryOccupant };
                                                        bufferObj = gb.Invoke(this, args);
                                                    }
                                                    else if (declaring != null && declaring.IsAssignableFrom(runtimeEmType))
                                                    {
                                                        args = new object[] { primaryOccupant };
                                                        bufferObj = gb.Invoke(base.EntityManager, args);
                                                    }
                                                    else
                                                    {
                                                        // Last resort: try invoking on EntityManager
                                                        args = new object[] { primaryOccupant };
                                                        bufferObj = gb.Invoke(base.EntityManager, args);
                                                    }
                                                }

                                                var enumerable = bufferObj as System.Collections.IEnumerable;
                                                if (enumerable != null)
                                                {
                                                    int bi = 0;
                                                    foreach (var elem in enumerable)
                                                    {
                                                        PlateUpTool_Integration.TDbg(coordPrefix + "        [" + bi + "]");
                                                        DumpObjectFields(elem, 3, coordPrefix);
                                                        bi++;
                                                    }
                                                    if (bi == 0)
                                                        PlateUpTool_Integration.TDbg(coordPrefix + "        (buffer is empty)");
                                                }
                                                else
                                                {
                                                    PlateUpTool_Integration.TDbg(coordPrefix + "        (buffer read but not enumerable)");
                                                }
                                            }
                                            catch (Exception ex)
                                            {
                                                PlateUpTool_Integration.TDbg(coordPrefix + "        (failed to read buffer via GetBuffer: " + ex.Message + ")");
                                            }
                                        }
                                        else
                                        {
                                            PlateUpTool_Integration.TDbg(coordPrefix + "        (GetBuffer<T> not found via reflection)");
                                        }
                                    }
                                    else
                                    {
                                        // Fall back to GetComponentData<managedType>
                                        try
                                        {
                                            var method = emType.GetMethods().FirstOrDefault(m => m.Name == "GetComponentData" && m.IsGenericMethod && m.GetParameters().Length == 1);
                                            if (method != null)
                                            {
                                                var gen = method.MakeGenericMethod(managedType);
                                                object compObj = gen.Invoke(base.EntityManager, new object[] { primaryOccupant });
                                                DumpObjectFields(compObj, 2, coordPrefix);
                                                // Once the whole CItemHolder is dumped, expand the entity it holds
                                                if (isItemHolder)
                                                    DumpHeldItemEntity(((CItemHolder)compObj).HeldItem, 2, coordPrefix);
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            PlateUpTool_Integration.TDbg(coordPrefix + "        (failed to read component data: " + ex.Message + ")");
                                        }
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                PlateUpTool_Integration.TDbg(coordPrefix + "        (failed to read component data: " + ex.Message + ")");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        PlateUpTool_Integration.TDbg(coordPrefix + "    (failed to enumerate components: " + ex.Message + ")");
                    }
                }
            }
            ReallyDumpAppliances();
            ReallyDumpMods();
        }

        // ===================================================================================================
        // Appliance data dump
        // ===================================================================================================
        protected void ReallyDumpAppliances()
        {
            PlateUpTool_Integration.TDbg("=== DumpAppliances: enumerating all appliances from GameData ===");
            try
            {
                var appliances = GameData.Main.Get<KitchenData.Appliance>();
                int count = 0;
                foreach (var appliance in appliances)
                {
                    DumpSingleAppliance(appliance, "[A" + count + "] ", 0);
                    count++;
                }
                PlateUpTool_Integration.TDbg("=== DumpAppliances: total=" + count + " ===");
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TDbg("DumpAppliances: failed to enumerate: " + ex.Message);
            }
        }

        // ===================================================================================================
        // Mods data dump
        // ===================================================================================================
        protected void ReallyDumpMods()
        {
            PlateUpTool_Integration.TDbg("=== DumpMods: enumerating loaded mods ===");
            try
            {
                try
                {
                    var mods = KitchenMods.ModPreload.Mods;
                    int count = 0;
                    if (mods != null)
                    {
                        foreach (var mod in mods)
                        {
                            try
                            {
                                PlateUpTool_Integration.TDbg("Mod[" + count + "]: Name=" + (mod != null ? (mod.Name ?? "(null)") : "(null-mod)"));
                            }
                            catch { }
                            count++;
                        }
                    }
                    PlateUpTool_Integration.TDbg("=== DumpMods: total=" + count + " ===");
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TDbg("DumpMods: failed to enumerate mods: " + ex.Message);
                }
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TDbg("DumpMods: unexpected error: " + ex.Message);
            }
        }

        private void DumpSingleAppliance(KitchenData.Appliance appliance, string prefix, int depth)
        {
            if (appliance == null) { PlateUpTool_Integration.TDbg(prefix + "(null appliance)"); return; }
            try
            {
                string name = appliance.Name ?? appliance.ID.ToString();
                string description = "(null)";
                try { description = appliance.Description.ToString(); } catch { }

                PlateUpTool_Integration.TDbg(prefix + "ID=" + appliance.ID + " Name=" + name + " Description=" + description);

                // Upgrades
                try
                {
                    var upgrades = appliance.Upgrades;
                    if (upgrades != null && upgrades.Count > 0)
                    {
                        PlateUpTool_Integration.TDbg(prefix + "  Upgrades (" + upgrades.Count + "):");
                        if (depth < 2)
                        {
                            foreach (var u in upgrades)
                                DumpSingleAppliance(u, prefix + "    [U] ", depth + 1);
                        }
                        else
                        {
                            PlateUpTool_Integration.TDbg(prefix + "    " + string.Join(", ", upgrades.Where(u => u != null).Select(u => u.ID + ":" + (u.Name ?? u.ID.ToString())).ToArray()));
                        }
                    }
                    else
                    {
                        PlateUpTool_Integration.TDbg(prefix + "  Upgrades: (none)");
                    }
                }
                catch (Exception ex) { PlateUpTool_Integration.TDbg(prefix + "  Upgrades: (error: " + ex.Message + ")"); }

                // Enchantments
                try
                {
                    var enchantments = appliance.Enchantments;
                    if (enchantments != null && enchantments.Count > 0)
                    {
                        PlateUpTool_Integration.TDbg(prefix + "  Enchantments (" + enchantments.Count + "):");
                        if (depth < 2)
                        {
                            foreach (var e in enchantments)
                                DumpSingleAppliance(e, prefix + "    [E] ", depth + 1);
                        }
                        else
                        {
                            PlateUpTool_Integration.TDbg(prefix + "    " + string.Join(", ", enchantments.Where(e => e != null).Select(e => e.ID + ":" + (e.Name ?? e.ID.ToString())).ToArray()));
                        }
                    }
                    else
                    {
                        PlateUpTool_Integration.TDbg(prefix + "  Enchantments: (none)");
                    }
                }
                catch (Exception ex) { PlateUpTool_Integration.TDbg(prefix + "  Enchantments: (error: " + ex.Message + ")"); }
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TDbg(prefix + "(error reading appliance: " + ex.Message + ")");
            }
        }

        // Attempt to get the managed Type for a ComponentType (if available)
        private Type GetManagedTypeFromComponentType(ComponentType ct)
        {
            try
            {
                // Some versions expose GetManagedType(), others do not
                var mi = typeof(ComponentType).GetMethod("GetManagedType", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (mi != null)
                {
                    return mi.Invoke(ct, null) as Type;
                }
            }
            catch { }
            return null;
        }

        // Resolve a friendly name for a ComponentType: prefer the managed type name, then try internal fields/properties, else fallback
        private string GetComponentTypeName(ComponentType ct)
        {
            try
            {
                var mt = GetManagedTypeFromComponentType(ct);
                if (mt != null) return mt.FullName ?? mt.Name;

                var ctType = ct.GetType();
                var fields = ctType.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                foreach (var f in fields)
                {
                    if (f.FieldType == typeof(Type))
                    {
                        var v = f.GetValue(ct) as Type;
                        if (v != null) return v.FullName ?? v.Name;
                    }
                    if (f.FieldType == typeof(string))
                    {
                        var s = f.GetValue(ct) as string;
                        if (!string.IsNullOrEmpty(s)) return s;
                    }
                }
                var props = ctType.GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                foreach (var p in props)
                {
                    if (p.PropertyType == typeof(Type))
                    {
                        var v = p.GetValue(ct) as Type;
                        if (v != null) return v.FullName ?? v.Name;
                    }
                    if (p.PropertyType == typeof(string))
                    {
                        var s = p.GetValue(ct) as string;
                        if (!string.IsNullOrEmpty(s)) return s;
                    }
                }
            }
            catch { }
            return ct.ToString();
        }

        // Dump public fields and properties of an object with indentation
        private void DumpObjectFields(object obj, int indentLevel, string prefix)
        {
            if (obj == null)
            {
                PlateUpTool_Integration.TDbg(prefix + new string(' ', indentLevel * 4) + "(null)");
                return;
            }
            var t = obj.GetType();
            var indent = new string(' ', indentLevel * 4);
            var fields = t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            foreach (var f in fields)
            {
                try
                {
                    object val = f.GetValue(obj);
                    if (val != null)
                    {
                        var vtype = val.GetType();
                        try
                        {
                            var countProp = vtype.GetProperty("Count");
                            var indexer = vtype.GetProperty("Item");
                            if (countProp != null && indexer != null)
                            {
                                int cnt = (int)countProp.GetValue(val);
                                PlateUpTool_Integration.TDbg(prefix + indent + f.Name + " Count=" + cnt + " (");
                                for (int ii = 0; ii < cnt; ii++)
                                {
                                    try { var it = indexer.GetValue(val, new object[] { ii }); PlateUpTool_Integration.TDbg(prefix + indent + "    [" + ii + "] = " + (it != null ? it.ToString() : "null")); } catch { PlateUpTool_Integration.TDbg(prefix + indent + "    [" + ii + "] = (error)"); }
                                }
                                PlateUpTool_Integration.TDbg(prefix + indent + ")");
                                continue;
                            }
                        }
                        catch { }
                    }
                    PlateUpTool_Integration.TDbg(prefix + indent + f.Name + " = " + (val != null ? val.ToString() : "null"));
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TDbg(prefix + indent + f.Name + " = (error: " + ex.Message + ")");
                }
            }
            var props = t.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            foreach (var p in props)
            {
                if (p.GetIndexParameters().Length > 0) continue;
                try
                {
                    object val = p.GetValue(obj);
                    // Special-case KitchenData.ItemList / SpecificComponents so we print the contained item IDs
                    if (val != null)
                    {
                        var vtype = val.GetType();
                        try
                        {
                            // Detect common ItemList shape: has Count property and indexer
                            var countProp = vtype.GetProperty("Count");
                            var indexer = vtype.GetProperty("Item");
                            if (countProp != null && indexer != null)
                            {
                                int cnt = (int)countProp.GetValue(val);
                                PlateUpTool_Integration.TDbg(prefix + indent + p.Name + " Count=" + cnt + " (");
                                for (int ii = 0; ii < cnt; ii++)
                                {
                                    try { var it = indexer.GetValue(val, new object[] { ii }); PlateUpTool_Integration.TDbg(prefix + indent + "    [" + ii + "] = " + (it != null ? it.ToString() : "null")); } catch { PlateUpTool_Integration.TDbg(prefix + indent + "    [" + ii + "] = (error)"); }
                                }
                                PlateUpTool_Integration.TDbg(prefix + indent + ")");
                                continue;
                            }
                        }
                        catch { }
                    }
                    PlateUpTool_Integration.TDbg(prefix + indent + p.Name + " = " + (val != null ? val.ToString() : "null"));
                }
                catch { }
            }
        }

        // Generic helper to read a DynamicBuffer<T> via the strongly-typed GetBuffer<T> and dump each element.
        // Invoked via reflection with the concrete element type to avoid calling GetBuffer via reflection directly.
        private void DumpBufferElements<T>(Entity entity, string coordPrefix) where T : struct, IBufferElementData
        {
            try
            {
                DynamicBuffer<T> buffer = GetBuffer<T>(entity);
                int bi = 0;
                foreach (var elem in buffer)
                {
                    PlateUpTool_Integration.TDbg(coordPrefix + "        [" + bi + "]");
                    DumpObjectFields(elem, 3, coordPrefix);
                    bi++;
                }
                if (bi == 0)
                    PlateUpTool_Integration.TDbg(coordPrefix + "        (buffer is empty)");
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TDbg(coordPrefix + "        (failed in DumpBufferElements<" + typeof(T).Name + ">: " + ex.Message + ")");
            }
        }

        // ===================================================================================================
        // Import logic
        // - Most appliances can be moved or updates safely
        // - Tables have to be moved before chairs are adjusted, and between these two we need the
        //       TablesUpdateGroup to run. That fixes tablesets, tablesetparts, chairs, ghostchairs etc
        // - Chairs dont exist, the only thing we can do is turn them, and when we do we need to update
        //       the target
        // ===================================================================================================
        protected bool ReallyImportStage1()
        {
            PlateUpTool_Integration.TDbg("Called to import from the clipboard, stage1");

            // Two ways for stage 1 to be given the design:
            //   * a client asked us to import, and PUT_NetSystem handed the state string it received
            //     into PendingImportState (the client did the clipboard/picture work on its own machine);
            //   * we are doing this for ourselves, so read it off this machine's clipboard as before.
            // Either way the result is the same PUTState, and everything below is unchanged.
            PUTState importedState = null;

            string wireState = PendingImportState;
            PendingImportState = null;   // consume it immediately: it belongs to this import only

            if (wireState != null)
            {
                PlateUpTool_Integration.TDbg("Importing the " + wireState.Length + " character state a client sent");
                try
                {
                    importedState = DecodeStateFromUrl(wireState);
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TDbg("Failed to decode the state a client sent: " + ex.Message);
                    UserFeedback("The host could not read the design your game sent - please report if unexpected");
                    return true;
                }
            }
            else
            {
                string clipboardError;
                string clipboardState = BuildStateFromClipboard(out clipboardError);   // PNG (or stego PNG) first, then text
                if (clipboardState == null)
                {
                    UserFeedback(clipboardError);
                    return true;
                }
                try
                {
                    importedState = DecodeStateFromUrl(clipboardState);
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TDbg("Failed to decode clipboard state: " + ex.Message);
                    UserFeedback("Failed to decode clipboard data as PlateUpTool URL or Picture - please report if unexpected");
                    return true;
                }
            }

            if (importedState == null)
            {
                PlateUpTool_Integration.TDbg("Decoding produced no state, aborting import");
                UserFeedback("Failed to decode clipboard data as PlateUpTool URL or Picture - please report if unexpected");
                return true;
            }

            PlateUpTool_Integration.TDbg("Decoded state: " + importedState.roomWidth + "x" + importedState.roomHeight +
                ", " + importedState.gridCells.Count + " cells, " + importedState.walls.Count + " walls");

            // - Verify the room dimensions match
            Bounds bounds = base.Bounds;
            int height = (int)(bounds.max.z - bounds.min.z + 1f);
            int width = (int)(bounds.max.x - bounds.min.x + 1f);
            PlateUpTool_Integration.TDbg("Game room size: " + width + " x " + height);

            if (importedState.roomWidth != width || importedState.roomHeight != height)
            {
                PlateUpTool_Integration.TDbg("Import aborted: imported layout is " + importedState.roomWidth + "x" + importedState.roomHeight +
                    " but current room is " + width + "x" + height);
                UserFeedback("Imported design is for a different room size, cannot continue");
                return true;
            }
            PlateUpTool_Integration.TDbg("Room dimensions match: " + width + "x" + height);

            // - Verify all walls/doors/hatches in the clipboard version match
            if (!VerifyWallLayout(importedState, bounds)) {
                PlateUpTool_Integration.TDbg("Hatches, walls and doors in imported data do not match this room");
                UserFeedback("Hatches, walls and doors in imported data do not match this room");
                return true;
            }

            // Cache imported state for stage2 and prepare pairings
            cachedImportedState = importedState;
            if (!PrepareImportPairings(importedState, bounds))
            {
                PlateUpTool_Integration.TDbg("Import aborted during preparation (see above for details)");
                // User feedback was inside routine
                return true;
            }

            // Place the non-chair appliances now (chairs are handled in stage2)
            LogImportStats(cachedPairings);
            PlaceAppliances(cachedPairings, bounds, cachedEmptyCells, cachedGameAppliances);

            // Move to stage 2 to allow table updates, then finish chairs
            ImportStage = STAGE2_WAITONTABLES;
            return false;
        }

        protected bool ReallyImportStage2()
        {
            PlateUpTool_Integration.TDbg("Called to finish import, stage 2");

            // Ensure we have prepared data (in case it wasn't cached for some reason)
            Bounds bounds = base.Bounds;
            if (cachedPairings == null || cachedImportedChairs == null)
            {
                if (cachedImportedState == null)
                {
                    PlateUpTool_Integration.TDbg("No cached import state available for stage2, aborting");
                    UserFeedback("Cached info missing - Please report");
                    return true;
                }
                if (!PrepareImportPairings(cachedImportedState, bounds))
                {
                    // User feedback from inside the room
                    PlateUpTool_Integration.TDbg("Failed to prepare import data for stage2, aborting");
                    return true;
                }
            }

            // For now, FixUpTableChairs is a simple pass-through that receives all imported chairs.
            FixUpTableChairs(cachedPairings, cachedImportedChairs);

            // After fixing up chairs' rotations, disable any chairs that point at imported tables.
            DisableTableChairs(cachedPairings, cachedImportedChairs);

            // Finished stage2 — signal completion
            ImportStage = STAGE4_WAITONCHAIRS;
            return false;
        }

        // Re-enumerate the world and disable ghost chairs that point at a table which
        // is one of the imported tables (i.e. present in `pairings`). Chairs that point
        // at tables we did not touch are ignored.
        private void DisableTableChairs(List<ImportPairing> pairings, List<PUTGridCell> importedChairs)
        {
            PlateUpTool_Integration.TDbg("DisableTableChairs: scanning world for chairs pointing at imported tables");

            if (pairings == null || pairings.Count == 0)
            {
                PlateUpTool_Integration.TDbg("DisableTableChairs: no pairings provided, nothing to do");
                return;
            }

            PlateUpTool_Integration.TDbg("DisableTableChairs: provided pairings count = " + pairings.Count + ", importedChairs count = " + (importedChairs == null ? 0 : importedChairs.Count));
            var bounds = base.Bounds;
            PlateUpTool_Integration.TDbg("DisableTableChairs: bounds = " + bounds + ", min.x=" + bounds.min.x + ", max.x=" + bounds.max.x + ", min.z=" + bounds.min.z + ", max.z=" + bounds.max.z);
            int roomWidth = Mathf.RoundToInt(bounds.max.x - bounds.min.x + 1f);
            int roomHeight = Mathf.RoundToInt(bounds.max.z - bounds.min.z + 1f);
            PlateUpTool_Integration.TDbg("DisableTableChairs: computed room size = " + roomWidth + " x " + roomHeight + " (putX in [0," + (roomWidth-1) + "], putY in [0," + (roomHeight-1) + "])");

            // Build set of table entities that were part of the import
            var importedTableEntities = new HashSet<Entity>();
            foreach (var p in pairings)
            {
                if (p.game.entity == Entity.Null)
                {
                    PlateUpTool_Integration.TDbg("DisableTableChairs: pairing has null game.entity, skipping");
                    continue;
                }
                try
                {
                    bool isTable = base.EntityManager.HasComponent<CApplianceTable>(p.game.entity);
                    if (isTable) {
                        PlateUpTool_Integration.TDbg("DisableTableChairs: table pairing -> game.entity=" + p.game.entity);
                        importedTableEntities.Add(p.game.entity);
                    }
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TDbg("DisableTableChairs: error inspecting pairing entity " + p.game.entity + ": " + ex.Message);
                }
            }

            PlateUpTool_Integration.TDbg("DisableTableChairs: discovered " + importedTableEntities.Count + " imported table entities");

            if (importedTableEntities.Count == 0)
            {
                PlateUpTool_Integration.TDbg("DisableTableChairs: no imported tables found in pairings");
                return;
            }

            // Build a position set so we know which chairs the import WANTS to keep enabled.
            var importedChairPositions = new HashSet<(int, int)>();
            if (importedChairs != null)
                foreach (var c in importedChairs)
                    importedChairPositions.Add((c.x, c.y));
            PlateUpTool_Integration.TDbg("DisableTableChairs: importedChairPositions count = " + importedChairPositions.Count);

            for (float roomH = bounds.max.z; roomH >= bounds.min.z; roomH -= 1f)
            {
                for (float roomW = bounds.min.x; roomW <= bounds.max.x; roomW += 1f)
                {
                    Vector3 gridPos = new Vector3(roomW, 0f, roomH);
                    Entity occupant = TileManager.GetOccupant(gridPos, OccupancyLayer.Default);

                    if (occupant == Entity.Null)
                    {
                        // Nothing here
                        continue;
                    }

                    int putX = Mathf.RoundToInt(gridPos.x - bounds.min.x);
                    int putY = Mathf.RoundToInt(bounds.max.z - gridPos.z);

                    // Only interested in ghost chairs
                    if (!base.EntityManager.HasComponent<CApplianceGhostChair>(occupant))
                    {
                        //PlateUpTool_Integration.TDbg("DisableTableChairs: occupant " + occupant + " at " + gridPos + " is not a ghost chair, skipping");
                        continue;
                    }
                    PlateUpTool_Integration.TDbg("DisableTableChairs: found GhostChair " + occupant + " at worldPos=" + gridPos + " -> put coords (" + putX + "," + putY + ")");

                    CApplianceGhostChair ghostChair;
                    CPosition position;
                    bool hasGhost = base.EntityManager.RequireComponent<CApplianceGhostChair>(occupant, out ghostChair);
                    bool hasPos = base.EntityManager.RequireComponent<CPosition>(occupant, out position);
                    if (!hasGhost || !hasPos)
                    {
                        PlateUpTool_Integration.TDbg("DisableTableChairs: occupant " + occupant + " at " + gridPos + " missing ghost/position components");
                        continue;
                    }

                    // ghostChair.Table already holds the entity reference — no need to derive the
                    // table position from the chair's rotation.
                    Entity targetOcc = ghostChair.Table;
                    PlateUpTool_Integration.TDbg("DisableTableChairs: ghost chair " + occupant + " at " + gridPos + " (put:" + putX + "," + putY + ") orientation=" + position.Rotation.ToOrientation() + " table=" + targetOcc);

                    if (targetOcc == Entity.Null)
                    {
                        PlateUpTool_Integration.TDbg("DisableTableChairs: no table entity for ghost chair " + occupant + " at " + gridPos);
                        continue;
                    }

                    bool pointsAtImported = importedTableEntities.Contains(targetOcc);
                    PlateUpTool_Integration.TDbg("DisableTableChairs: table entity " + targetOcc + " isImportedTable=" + pointsAtImported);

                    if (pointsAtImported)
                    {
                        // Enable or disable based on whether the import wants a chair here.
                        bool shouldBeEnabled = importedChairPositions.Contains((putX, putY));
                        try
                        {
                            ghostChair.IsDisabled = !shouldBeEnabled;
                            base.EntityManager.SetComponentData(occupant, ghostChair);
                            PlateUpTool_Integration.TDbg((shouldBeEnabled ? "Enabled" : "Disabled") + " ghost chair entity " + occupant + " at " + gridPos + " (put:" + putX + "," + putY + ") table=" + targetOcc);
                        }
                        catch (Exception ex)
                        {
                            PlateUpTool_Integration.TDbg("Failed to update ghost chair entity " + occupant + " at " + gridPos + ": " + ex.Message);
                        }
                    }
                    else
                    {
                        PlateUpTool_Integration.TDbg("DisableTableChairs: ghost chair " + occupant + " at " + gridPos + " points to a table we did not import (target=" + targetOcc + ") - leaving as-is");
                    }
                }
            }
        }

        // ===================================================================================================
        // Utility functions
        // ===================================================================================================

        // -------------------------------------------------------------------------------------
        // Appliance matching helpers (used by ReallyImport)
        // -------------------------------------------------------------------------------------

        // Returns true if a cell/appliance carries a non-empty additionalData list.
        private static bool HasAdditionalData(List<int> items) => items != null && items.Count > 0;

        // Order-independent equality check for two additionalData lists.
        private static bool AdditionalDataMatch(List<int> a, List<int> b)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            if (a.Count != b.Count) return false;
            var sortedA = a.OrderBy(x => x).ToList();
            var sortedB = b.OrderBy(x => x).ToList();
            for (int i = 0; i < sortedA.Count; i++)
                if (sortedA[i] != sortedB[i]) return false;
            return true;
        }


        // -------------------------------------------------------------------------------------
        // Placement helpers (used by ReallyImport)
        // -------------------------------------------------------------------------------------

        // Converts PUT grid coordinates back to the game world position.
        private static Vector3 PutToWorld(int putX, int putY, Bounds bounds)
        {
            return new Vector3(bounds.min.x + putX, 0f, bounds.max.z - putY);
        }

        // Helper to produce a concise "(put=X,Y)" string from a world-space position
        // and room bounds (inverse of PutToWorld). Also provide an overload for
        // when PUT ints are already available.
        private static string PutCoordsToString(Vector3 pos, Bounds bounds)
        {
            int putX = Mathf.RoundToInt(pos.x - bounds.min.x);
            int putY = Mathf.RoundToInt(bounds.max.z - pos.z);
            return "(put=" + putX + "," + putY + " world=" + PosToString(pos) + ")";
        }

        private static string PutCoordsToString(int putX, int putY, Bounds bounds)
        {
            Vector3 world = PutToWorld(putX, putY, bounds);
            return "(put=" + putX + "," + putY + " world=" + PosToString(world) + ")";
        }

        // Small helper to format a Vector3 to concise string matching existing logs.
        private static string PosToString(Vector3 pos)
        {
            return "(" + pos.x + "," + pos.y + "," + pos.z + ")";
        }

        // Evict whatever occupies fromPos to the first available empty cell.
        // emptyCells and occupantMap are kept in sync.
        // Returns a dictionary key from a world-space position using integer rounding,
        // avoiding float equality / hash collisions in Dictionary<Vector3,…> lookups.
        private static (int, int) OccupantKey(Vector3 pos) =>
            (Mathf.RoundToInt(pos.x), Mathf.RoundToInt(pos.z));

        private void EvictToEmpty(Vector3 fromPos, Bounds bounds, List<Vector3> emptyCells, Dictionary<(int, int), Entity> occupantMap, List<GameAppliance> gameAppliances)
        {
            if (emptyCells.Count == 0)
            {
                PlateUpTool_Integration.TDbg("EvictToEmpty: no empty cell available, cannot evict from " + fromPos);
                return;
            }
            // Default selection: first empty cell
            int chosenIdx = 0;
            Vector3 toPos = emptyCells[0];

            // Fetch occupant early so we can inspect its components while choosing
            // a suitable empty cell. If there's no occupant, bail out now.
            Entity occupant;
            if (!occupantMap.TryGetValue(OccupantKey(fromPos), out occupant))
            {
                PlateUpTool_Integration.TDbg("EvictToEmpty: no entity in map at " + fromPos);
                return;
            }

            // If the occupant must be against a wall, prefer an empty cell that has
            // a neighbouring feature (wall/door/hatch). Also set rotation so the
            // appliance faces the wall when moved.
            if (base.EntityManager.HasComponent<CMustHaveWall>(occupant))
            {
                // Direction indices used by LayoutHelpers.Directions: 0=Up,1=Down,2=Left,3=Right
                int[] dirToRotation = new int[] { 0, 2, 3, 1 };
                bool found = false;
                for (int i = 0; i < emptyCells.Count; i++)
                {
                    var candidate = emptyCells[i];
                    // Check each side for a feature (wall/door/hatch). checkGridFeatures returns null when no feature.
                    for (int d = 0; d < 4; d++)
                    {
                        Vector3 neighbour = candidate + (Vector3)LayoutHelpers.Directions[d];
                        string feature = checkGridFeatures(candidate, neighbour);
                        // Require an actual wall (not door/hatch) for CMustHaveWall
                        if (feature == "wall")
                        {
                            chosenIdx = i;
                            toPos = candidate;
                            found = true;
                            // Set rotation on the occupant so it will face the wall when moved
                            int rot = dirToRotation[d];
                            if (base.EntityManager.HasComponent<CPosition>(occupant))
                            {
                                var pos = base.EntityManager.GetComponentData<CPosition>(occupant);
                                pos.Rotation = RotationToQuaternion(rot);
                                base.EntityManager.SetComponentData(occupant, pos);
                            }
                            // Also update stored GameAppliance rotation if present
                            var gaFound = gameAppliances?.FirstOrDefault(g => g.entity == occupant);
                            if (gaFound != null) gaFound.rotation = rot;
                            PlateUpTool_Integration.TDbg("EvictToEmpty: selected wall-adjacent empty cell " + PutCoordsToString(toPos, bounds) + " with rotation=" + rot);
                            break;
                        }
                    }
                    if (found) break;
                }
            }
            emptyCells.RemoveAt(chosenIdx);
            emptyCells.Add(fromPos);   // fromPos will be free once the move completes
            occupantMap.Remove(OccupantKey(fromPos));
            occupantMap[OccupantKey(toPos)] = occupant;
            MoveEntityInGame(occupant, toPos, fromPos);
            // If we have a GameAppliance for this entity, update its stored world and PUT coords
            var ga = gameAppliances?.FirstOrDefault(g => g.entity == occupant);
            if (ga != null)
            {
                ga.worldX = toPos.x;
                ga.worldZ = toPos.z;
                ga.putX = Mathf.RoundToInt(toPos.x - bounds.min.x);
                ga.putY = Mathf.RoundToInt(bounds.max.z - toPos.z);
            }
            PlateUpTool_Integration.TDbg("Evicted occupant from " + PutCoordsToString(fromPos, bounds) + " -> " + PutCoordsToString(toPos, bounds));
        }

        // Move appliance to targetPos and keep emptyCells and occupantMap in sync.
        private void MoveAppliance(GameAppliance appliance, Vector3 targetPos, Bounds bounds, List<Vector3> emptyCells, Dictionary<(int, int), Entity> occupantMap)
        {
            Vector3 fromPos = new Vector3(appliance.worldX, 0f, appliance.worldZ);

            // Switch which cell is considered empty
            emptyCells.Remove(targetPos);
            emptyCells.Add(fromPos);
            occupantMap.Remove(OccupantKey(fromPos));
            occupantMap[OccupantKey(targetPos)] = appliance.entity;

            // Now move the entity into the destination cell
            MoveEntityInGame(appliance.entity, targetPos, fromPos);
            int toPutX = Mathf.RoundToInt(targetPos.x - bounds.min.x);
            int toPutY = Mathf.RoundToInt(bounds.max.z - targetPos.z);
            PlateUpTool_Integration.TDbg("Moved appliance (id=" + appliance.applianceId + ") from " + PutCoordsToString(appliance.putX, appliance.putY, bounds) + " -> " + PutCoordsToString(targetPos, bounds));
            appliance.worldX = targetPos.x;
            appliance.worldZ = targetPos.z;
            appliance.putX = toPutX;
            appliance.putY = toPutY;
        }

        // Common helper to move an entity to a new world position and perform any
        // extra actions required for table-set parts.
        private void MoveEntityInGame(Entity entity, Vector3 targetPos, Vector3 fromPos)
        {
            try
            {
                if (!base.EntityManager.Exists(entity))
                {
                    PlateUpTool_Integration.TDbg("MoveEntityTo: entity " + entity + " does not exist");
                    return;
                }

                // Update CPosition
                if (base.EntityManager.HasComponent<CPosition>(entity))
                {
                    var pos = base.EntityManager.GetComponentData<CPosition>(entity);
                    pos.Position = targetPos;
                    base.EntityManager.SetComponentData(entity, pos);

                    TileManager.SetOccupant(fromPos, default(Entity), OccupancyLayer.Default);
                    TileManager.SetOccupant(targetPos, entity, OccupancyLayer.Default);
                }
                else
                {
                    PlateUpTool_Integration.TDbg("MoveEntityTo: entity " + entity + " missing CPosition component");
                }

                // If this entity is part of a table set, clear out the TableSet so it gets rebuilt
                if (base.EntityManager.HasComponent<CPartOfTableSet>(entity))
                {
                    PlateUpTool_Integration.TDbg("MoveEntityTo: entity " + entity + " is part of a table set — performing table-set handling");
                    CPartOfTableSet PoS;
                    base.EntityManager.RequireComponent<CPartOfTableSet>(entity, out PoS);

                    NativeArray<CTableSetParts> allParts = GetBuffer<CTableSetParts>(PoS).ToNativeArray(Allocator.Temp);
                    for (int i = 0; i < allParts.Length; i++)
                    {
                        base.EntityManager.RemoveComponent<CPartOfTableSet>(allParts[i]);
                    }
                    allParts.Dispose();
                    base.EntityManager.DestroyEntity(PoS);
                }

                // If this entity is a decoration then move its indicator as well
                if (base.EntityManager.HasComponent<CGivesDecoration>(entity) &&
                    base.EntityManager.HasComponent<CHasIndicator>(entity)) {
                    PlateUpTool_Integration.TDbg("MoveEntityTo: entity " + entity + " is a decoration - move the indicator");
                    var indic = base.EntityManager.GetComponentData<CHasIndicator>(entity);
                    var position = base.EntityManager.GetComponentData<CPosition>(indic.Indicator);
                    position.Position = targetPos;
                    base.EntityManager.SetComponentData(indic.Indicator, position);
                }

            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TDbg("MoveEntityTo: error moving entity " + entity + " to " + targetPos + ": " + ex.Message);
            }
        }

        // Map the PUT int rotation (0=Up, 1=Right, 2=Down, 3=Left) to the game's Orientation enum.
        private static Orientation RotationToOrientation(int rotation)
        {
            switch (rotation)
            {
                case 1: return Orientation.Right;
                case 2: return Orientation.Down;
                case 3: return Orientation.Left;
                default: return Orientation.Up;
            }
        }

        // Map the game's Orientation enum back to a PUT int rotation (0=Up, 1=Right, 2=Down, 3=Left).
        private static int OrientationToRotation(Orientation orientation)
        {
            switch (orientation)
            {
                case Orientation.Right: return 1;
                case Orientation.Down:  return 2;
                case Orientation.Left:  return 3;
                default:                return 0; // Up
            }
        }

        // Write a PUT int rotation back to a CPosition.Rotation quaternion using the game's
        // canonical ToRotation() so the value is consistent with what the game produces.
        private static Unity.Mathematics.quaternion RotationToQuaternion(int rotation)
        {
            return RotationToOrientation(rotation).ToRotation();
        }

        // The highest extraData value this mod will write into a CVariableProvider.  The export only ever
        // produces ice cream flavours (0=Vanilla, 1=Chocolate, 2=Strawberry), so a bigger number is either
        // some other kind of variable we do not know how to set, or a number that arrived broken.
        private const int MaxVariableValue = 2;

        // Correct the rotation and attributes of an entity to match the imported cell.
        private void FixUpAppliance(Entity entity, PUTGridCell target)
        {
            // Fix rotation via CPosition
            var position = base.EntityManager.GetComponentData<CPosition>(entity);
            position.Rotation = RotationToQuaternion(target.rotation);
            base.EntityManager.SetComponentData(entity, position);
            PlateUpTool_Integration.TDbg("FixUp entity " + entity + ": rotation set to " + target.rotation);

            // -----------------------------------------------------------------------------------
            // ExtraData handling:
            // -----------------------------------------------------------------------------------
            // We use extraData to help identify alternatives for things like rotating grabbers,
            // icecream. We cannot do things based off ID for example as there are mods which also
            // provide rotating grabbers. Therefore try to do things based on component data,
            // assuming we never have an item with two things that drive alternatives (we do have
            // additionalData if we ever need it).
            // WARNING: The same order of priority needs to be mirrored into the FixUpAppliance,
            // ReallyExport and ScanGameGrid routines. Search for "ExtraData handling" to find
            // the places
            // -----------------------------------------------------------------------------------
            // Fix up appliance types with precedence:

            // Teleporters have a CConveyTeleport and set extraData == GroupID (their id)
            if (base.EntityManager.HasComponent<CConveyTeleport>(entity))
            {
                // Nothing to do here: Code left here so priority tree matches the export code
                // We dont remap IDs for teleporters, we just match
            }

            // Fix grabber direction — extraData contains the Orientation to use
            else if (base.EntityManager.HasComponent<CConveyPushRotatable>(entity))
            {
                // extraData arrives from a state string, which may have been typed by hand or mangled
                // on the way, so it is checked before it is handed to the game: Orientation is a
                // four-value enum and an out-of-range number here would give the grabber a target the
                // game has never seen.  A number we do not recognise leaves the grabber pointing the
                // way it already did.
                Orientation dir;
                if (IsLegalOrientation(target.extraData, out dir))
                {
                    var grabber = base.EntityManager.GetComponentData<CConveyPushRotatable>(entity);
                    grabber.Target = dir;
                    base.EntityManager.SetComponentData(entity, grabber);
                    PlateUpTool_Integration.TDbg("FixUp entity " + entity + ": grabber target set to " + grabber.Target);
                }
                else
                {
                    PlateUpTool_Integration.TDbg("FixUp entity " + entity + ": ignoring grabber target " + target.extraData
                        + " (not one of Up/Right/Down/Left), leaving it as it was");
                }
            }

            // Fix ice cream flavour — 0=Vanilla, 1=Chocolate, 2=Strawberry (mirrors ScanGameGrid read)
            else if (base.EntityManager.HasComponent<CVariableProvider>(entity))
            {
                // Same story as the grabber above: a value straight off the wire could be any 32-bit
                // number, and this one decides what the machine hands out.  Only the handful of values
                // the export itself produces are written; anything else leaves the game's own setting
                // alone.
                if (target.extraData >= 0 && target.extraData <= MaxVariableValue)
                {
                    var provider = base.EntityManager.GetComponentData<CVariableProvider>(entity);
                    provider.Current = target.extraData;
                    base.EntityManager.SetComponentData(entity, provider);
                    PlateUpTool_Integration.TDbg("FixUp entity " + entity + ": variable provider set to " + target.extraData);
                }
                else
                {
                    PlateUpTool_Integration.TDbg("FixUp entity " + entity + ": ignoring variable provider value "
                        + target.extraData + " (expected 0 to " + MaxVariableValue + "), leaving it as it was");
                }
            }
        }

        // The four directions the game's Orientation enum knows about, used to vet an imported extraData
        // number before it is cast into that enum.  False means "do not write anything".
        private static bool IsLegalOrientation(int value, out Orientation orientation)
        {
            switch (value)
            {
                case (int)Orientation.Up:    orientation = Orientation.Up;    return true;
                case (int)Orientation.Right: orientation = Orientation.Right; return true;
                case (int)Orientation.Down:  orientation = Orientation.Down;  return true;
                case (int)Orientation.Left:  orientation = Orientation.Left;  return true;
                default: orientation = Orientation.Up; return false;
            }
        }

        // Place each paired appliance at its imported target position, evicting any
        // unexpected occupant first, then fix up rotation/attributes.
        private void PlaceAppliances(List<ImportPairing> pairings, Bounds bounds, List<Vector3> emptyCells, List<GameAppliance> gameAppliances)
        {
            // Build occupant map from ALL game appliances so that unmatched appliances
            // (e.g. a table removed from the import) are still visible as blockers.
            // Integer (putX,putY) keys via OccupantKey() avoid float equality/hash issues.
            var occupantMap = new Dictionary<(int, int), Entity>();
            foreach (var ga in gameAppliances)
                occupantMap[OccupantKey(new Vector3(ga.worldX, 0f, ga.worldZ))] = ga.entity;
            PlateUpTool_Integration.TDbg("PlaceAppliances: occupantMap has " + occupantMap.Count + " entries");

            foreach (var p in pairings)
            {
                Vector3 targetPos = PutToWorld(p.imported.x, p.imported.y, bounds);
                Entity currentOccupant;
                occupantMap.TryGetValue(OccupantKey(targetPos), out currentOccupant);
                PlateUpTool_Integration.TDbg("Pairing imp=" + p.imported.applianceId + "@(" + PutCoordsToString(targetPos, bounds) + ") mapOccupant=" + currentOccupant.Index + ":" + currentOccupant.Version + " gameEntity=" + p.game.entity.Index + ":" + p.game.entity.Version);

                if (currentOccupant == p.game.entity)
                {
                    // Already in the right cell — only attributes may need correcting.
                    PlateUpTool_Integration.TDbg("Appliance id=" + p.game.applianceId +
                        " already at target " + targetPos + ", skipping move");
                }
                else
                {
                    if (currentOccupant != Entity.Null)
                    {
                        // Something else is blocking the target cell — move it out of the way first.
                        PlateUpTool_Integration.TDbg("Evicting occupant entity " + currentOccupant.Index + ":" + currentOccupant.Version + " from " + PutCoordsToString(targetPos, bounds));
                        EvictToEmpty(targetPos, bounds, emptyCells, occupantMap, gameAppliances);
                    }
                    MoveAppliance(p.game, targetPos, bounds, emptyCells, occupantMap);
                }

                FixUpAppliance(p.game.entity, p.imported);
            }
        }

        // For each imported chair, find the ghost chair entity at its world position and correct its
        // rotation by picking the matching entry from the CGhostChairTableCandidates buffer (which
        // maps each possible facing to its target table). The ghost chair's Table reference is updated
        // to match, IsDisabled is cleared, and position.Rotation is written back.
        // Chairs already at the desired rotation are left unchanged (their IsDisabled state is handled
        // separately by DisableTableChairs). The pairings parameter is unused here but kept for
        // symmetry with DisableTableChairs.
        private void FixUpTableChairs(List<ImportPairing> pairings, List<PUTGridCell> importedChairs)
        {
            PlateUpTool_Integration.TDbg("FixUpTableChairs: processing imported chairs");

            if (importedChairs == null || importedChairs.Count == 0)
            {
                PlateUpTool_Integration.TDbg("No imported chairs to process");
                return;
            }

            var bounds = base.Bounds;

            foreach (var impChair in importedChairs)
            {
                try
                {
                    Vector3 worldPos = PutToWorld(impChair.x, impChair.y, bounds);
                    Entity occupant = TileManager.GetOccupant(worldPos, OccupancyLayer.Default);
                    if (occupant == Entity.Null)
                    {
                        PlateUpTool_Integration.TDbg("No occupant at imported chair location (" + impChair.x + "," + impChair.y + ") - skipping");
                        continue;
                    }

                    CApplianceChair applianceChair;
                    CApplianceGhostChair applianceGhostChair;
                    CPosition position;

                    bool hasChair = base.EntityManager.RequireComponent<CApplianceChair>(occupant, out applianceChair);
                    bool hasGhost = base.EntityManager.RequireComponent<CApplianceGhostChair>(occupant, out applianceGhostChair);
                    bool hasPos   = base.EntityManager.RequireComponent<CPosition>(occupant, out position);

                    if (!hasChair || !hasGhost || !hasPos)
                    {
                        PlateUpTool_Integration.TDbg("Occupant at (" + impChair.x + "," + impChair.y + ") missing components: " +
                            (hasChair ? "" : "CApplianceChair ") + (hasGhost ? "" : "CApplianceGhostChair ") + (hasPos ? "" : "CPosition "));
                        continue;
                    }

                    int currentRot = OrientationToRotation(position.Rotation.ToOrientation());
                    int desiredRot = impChair.rotation;
                    if (currentRot == desiredRot)
                    {
                        PlateUpTool_Integration.TDbg("Chair at (" + impChair.x + "," + impChair.y + ") already at desired rotation " + desiredRot + " - skipping");
                        continue;
                    }

                    // Read ghost chair table candidates buffer
                    try
                    {
                        if (!base.EntityManager.HasComponent<Kitchen.CGhostChairTableCandidates>(occupant))
                        {
                            PlateUpTool_Integration.TDbg("No CGhostChairTableCandidates buffer present for occupant " + occupant + " at (" + impChair.x + "," + impChair.y + ")");
                            continue;
                        }

                        DynamicBuffer<Kitchen.CGhostChairTableCandidates> buffer = GetBuffer<Kitchen.CGhostChairTableCandidates>(occupant);
                        if (buffer.Length == 0)
                        {
                            PlateUpTool_Integration.TDbg("No CGhostChairTableCandidates buffer entries for occupant " + occupant + " at (" + impChair.x + "," + impChair.y + ")");
                            continue;
                        }

                        bool found = false;
                        Orientation desiredOrientation = RotationToOrientation(desiredRot);
                        PlateUpTool_Integration.TDbg("Scanning " + buffer.Length + " CGhostChairTableCandidates for desired=" + desiredOrientation + " (rot=" + desiredRot + ")");
                        for (int i = 0; i < buffer.Length; i++)
                        {
                            var entry = buffer[i];
                            Orientation entryOrientation = entry.Rotation.ToOrientation();
                            PlateUpTool_Integration.TDbg("  candidate[" + i + "]: Rotation=" + entry.Rotation + " (" + entryOrientation + ") Table=" + entry.Table);
                            if (entryOrientation == desiredOrientation)
                            {
                                // Log previous & new table if possible
                                try { PlateUpTool_Integration.TDbg("Found candidate: Rotation=" + entry.Rotation + " Table=" + entry.Table); } catch { }
                                try { PlateUpTool_Integration.TDbg("Previous ghost table=" + applianceGhostChair.Table); } catch { }

                                applianceGhostChair.Table = entry.Table;
                                found = true;
                                break;
                            }
                        }
                        if (!found)
                        {
                            PlateUpTool_Integration.TDbg("No CGhostChairTableCandidates entry matched for chair at " + impChair.x + "," + impChair.y + " rot=" + desiredRot);
                            continue;
                        }

                        // Apply position rotation and update ghost chair component
                        position.Rotation = RotationToQuaternion(desiredRot);
                        applianceGhostChair.IsDisabled = false;
                        base.EntityManager.SetComponentData(occupant, position);
                        base.EntityManager.SetComponentData(occupant, applianceGhostChair);
                        PlateUpTool_Integration.TDbg("Adjusted chair at " + impChair.x + "," + impChair.y + " from rot=" + currentRot + " to rot=" + desiredRot + ", cleared IsDisabled");
                    }
                    catch (Exception ex)
                    {
                        PlateUpTool_Integration.TDbg("Failed to read CGhostChairTableCandidates for occupant " + occupant + " at (" + impChair.x + "," + impChair.y + "): " + ex.Message);
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TDbg("Error processing imported chair at (" + impChair.x + "," + impChair.y + "): " + ex.Message);
                }
            }
        }

        // Returns true if importedChairs contains a chair at (x, y) with the given rotation.
        private static bool HasChairFacing(
            Dictionary<(int, int), PUTGridCell> chairByPos, int x, int y, int expectedRotation)
        {
            PUTGridCell chair;
            return chairByPos.TryGetValue((x, y), out chair) && chair.rotation == expectedRotation;
        }

        private static void LogImportStats(List<ImportPairing> pairings)
        {
            int noChange    = 0;
            int attrOnly    = 0;
            int needsMove   = 0;

            foreach (var p in pairings)
            {
                bool samePos  = p.imported.x == p.game.putX && p.imported.y == p.game.putY;
                bool sameRot  = p.imported.rotation  == p.game.rotation;
                bool sameAttr = p.imported.extraData == p.game.extraData;

                if (samePos && sameRot && sameAttr)
                    noChange++;
                else if (samePos)
                    attrOnly++;
                else
                    needsMove++;
            }

            PlateUpTool_Integration.TDbg(
                "Import stats: " + noChange + " need no changes, " +
                attrOnly + " need rotation/attribute fix only, " +
                needsMove + " need to be moved");
        }

        // Prepare import pairings and cache relevant lists for stage2 processing.
        // Returns true on success, false on failure (import should be aborted).
        private bool PrepareImportPairings(PUTState importedState, Bounds bounds)
        {
            // Build list of all imported appliances
            var importedAppliances = importedState.gridCells.ToList();
            PlateUpTool_Integration.TDbg("Imported appliances: " + importedAppliances.Count);

            // Scan the game grid to build the working lists for the import
            ScanGameGrid(bounds,
                out var gameAppliances,
                out var chairApplianceIds,
                out var emptyCells);

            // Partition imported list into non-chairs and chairs
            var importedNonChairs = importedAppliances.Where(c => !chairApplianceIds.Contains(c.applianceId)).ToList();
            var importedChairs    = importedAppliances.Where(c =>  chairApplianceIds.Contains(c.applianceId)).ToList();

            PlateUpTool_Integration.TDbg("Game appliances: " + gameAppliances.Count +
                ", chair IDs: " + chairApplianceIds.Count + ", empty cells: " + emptyCells.Count);
            PlateUpTool_Integration.TDbg("Import non-chairs: " + importedNonChairs.Count +
                ", import chairs: " + importedChairs.Count);

            // Verify that every imported non-chair appliance has a game appliance to fulfil it.
            var pairings = MatchAppliances(importedNonChairs, gameAppliances);
            if (pairings == null)
            {
                PlateUpTool_Integration.TDbg("Import aborted: appliance inventory does not match (see above for details)");
                UserFeedback("Cannot proceed as there as appliances in the imported data not available in this room");
                return false;
            }
            PlateUpTool_Integration.TDbg("All " + pairings.Count + " non-chair appliances matched");

            // Cache for stage2
            cachedPairings = pairings;
            cachedImportedChairs = importedChairs;
            cachedGameAppliances = gameAppliances;

            // Reorder empty cells so that world positions which are also empty
            // in the imported grid are processed first. This avoids moving an
            // appliance out of the way only to later move over it again.
            var importedOccupied = new HashSet<(int, int)>(importedAppliances.Select(c => (c.x, c.y)));
            emptyCells.Sort((va, vb) => {
                int ax = Mathf.RoundToInt(va.x - bounds.min.x);
                int ay = Mathf.RoundToInt(bounds.max.z - va.z);
                int bx = Mathf.RoundToInt(vb.x - bounds.min.x);
                int by = Mathf.RoundToInt(bounds.max.z - vb.z);
                bool aOcc = importedOccupied.Contains((ax, ay));
                bool bOcc = importedOccupied.Contains((bx, by));
                if (aOcc == bOcc) return 0;
                return aOcc ? 1 : -1;
            });

            cachedEmptyCells = emptyCells;

            return true;
        }

        // Matching logic (per-import-item greedy): prefer
        // 1) applianceId + additionalData + extraData
        // 2) applianceId + additionalData (any extraData)
        // 3) applianceId + extraData
        // 4) applianceId only
        // Returns the full pairings list, or null if any imported appliance cannot be matched.
        private static List<ImportPairing> MatchAppliances(
            List<PUTGridCell> imported,
            List<GameAppliance> available)
        {
            var remaining = new List<GameAppliance>(available);
            var pairings = new List<ImportPairing>();

            PlateUpTool_Integration.TDbg("MatchAppliances: " + imported.Count + " imported, " + available.Count + " game appliances");
            PlateUpTool_Integration.TDbg("  Imported IDs: " + string.Join(", ", imported.Select(c => c.applianceId + "@(" + c.x + "," + c.y + ")").ToArray()));
            PlateUpTool_Integration.TDbg("  Game IDs:     " + string.Join(", ", available.Select(g => g.applianceId + (g.altId != 0 ? "/alt" + g.altId : "") + "@(" + g.putX + "," + g.putY + ")").ToArray()));

            // Greedily match each imported cell in ID order, but prefer imported
            // cells that carry additionalData so exact-configured grabbers are
            // matched first. This avoids a no-additionalData imported cell
            // claiming a game appliance that actually has additionalData.
            foreach (var imp in imported.OrderBy(c => c.applianceId)
                                          .ThenByDescending(c => HasAdditionalData(c.additionalData)))
            {
                // Candidates matching by applianceId (or altId)
                var candidates = remaining.Where(g => (g.applianceId == imp.applianceId || (g.altId != 0 && g.altId == imp.applianceId))).ToList();
                // If multiple candidates exist, log their additionalData for diagnostics
                if (candidates.Count > 1)
                {
                    try
                    {
                        PlateUpTool_Integration.TDbg("  Multiple candidates for imp=" + imp.applianceId + "@(" + imp.x + "," + imp.y + ") count=" + candidates.Count);
                        PlateUpTool_Integration.TDbg("    imp.additionalData=" + (HasAdditionalData(imp.additionalData) ? string.Join(",", imp.additionalData) : "(none)"));
                        foreach (var g in candidates)
                        {
                            PlateUpTool_Integration.TDbg("    candidate at put=(" + g.putX + "," + g.putY + ") additionalData=" + (HasAdditionalData(g.additionalData) ? string.Join(",", g.additionalData) : "(none)"));
                        }
                    }
                    catch { }
                }
                if (candidates.Count == 0)
                {
                    PlateUpTool_Integration.TDbg("  FAIL no candidate: imp=" + imp.applianceId + " at (" + imp.x + "," + imp.y + ")");
                    PlateUpTool_Integration.TDbg("  Remaining game IDs: " + string.Join(", ", remaining.Select(g => g.applianceId + (g.altId != 0 ? "/alt" + g.altId : "") + "@(" + g.putX + "," + g.putY + ")").ToArray()));
                    return null;
                }

                GameAppliance match = null;

                // 1) applianceId + additionalData + extraData
                if (HasAdditionalData(imp.additionalData))
                    match = candidates.FirstOrDefault(g => AdditionalDataMatch(g.additionalData, imp.additionalData) && g.extraData == imp.extraData);

                // 2) applianceId + additionalData (any extraData)
                if (match == null && HasAdditionalData(imp.additionalData))
                    match = candidates.FirstOrDefault(g => AdditionalDataMatch(g.additionalData, imp.additionalData));

                // 3) applianceId + extraData
                if (match == null)
                    match = candidates.FirstOrDefault(g => g.extraData == imp.extraData);

                // 4) applianceId only (fallback to any candidate). Prefer a
                // candidate that also has no additionalData when the imported
                // cell lacks additionalData so plain grabbers match plain
                // grabbers before claiming configured ones.
                if (match == null)
                {
                    if (!HasAdditionalData(imp.additionalData))
                        match = candidates.FirstOrDefault(g => !HasAdditionalData(g.additionalData)) ?? candidates[0];
                    else
                        match = candidates[0];
                }

                PlateUpTool_Integration.TDbg("  Matched: imp=" + imp.applianceId + "@(" + imp.x + "," + imp.y + ") -> game=" + match.applianceId + "@(" + match.putX + "," + match.putY + ")");
                pairings.Add(new ImportPairing(imp, match));
                remaining.Remove(match);
            }

            return pairings;
        }

        // Scan the game grid and produce the three working lists needed by ReallyImport:
        //   gameAppliances  – every non-chair occupant with effective ID/rotation/extraData
        //   chairApplianceIds – set of applianceIds that are ghost chairs (for partitioning the import list)
        //   emptyCells      – world positions of squares with no primary occupant
        private void ScanGameGrid(
            Bounds bounds,
            out List<GameAppliance> gameAppliances,
            out HashSet<int> chairApplianceIds,
            out List<Vector3> emptyCells)
        {
            gameAppliances    = new List<GameAppliance>();
            chairApplianceIds = new HashSet<int>();
            emptyCells        = new List<Vector3>();

            for (float roomH = bounds.max.z; roomH >= bounds.min.z; roomH -= 1f)
            {
                int yPos = 0 - (int)(roomH - bounds.max.z);
                for (float roomW = bounds.min.x; roomW <= bounds.max.x; roomW += 1f)
                {
                    int xPos = (int)(roomW - bounds.min.x);
                    Vector3 gridPos = new Vector3(roomW, 0f, roomH);
                    Entity occupant = TileManager.GetOccupant(gridPos, OccupancyLayer.Default);

                    if (occupant == Entity.Null)
                    {
                        // Skip the tile if it's the space immediately next to an outside front door
                        bool skipOutsideFrontDoor = false;
                        for (int d = 0; d < 4; d++)
                        {
                            Vector3 neighbour = gridPos + (Vector3)LayoutHelpers.Directions[d];
                            CLayoutFeature feature;
                            if (TryGetFeature(gridPos, neighbour, out feature))
                            {
                                if (feature.Type == FeatureType.FrontDoor && TileManager.GetRoom(neighbour) != TileManager.GetRoom(gridPos))
                                {
                                    skipOutsideFrontDoor = true;
                                    break;
                                }
                            }
                        }
                        if (skipOutsideFrontDoor) continue;
                        emptyCells.Add(gridPos);
                        continue;
                    }

                    CAppliance appliance; CPosition position;
                    base.EntityManager.RequireComponent<CAppliance>(occupant, out appliance);
                    base.EntityManager.RequireComponent<CPosition>(occupant, out position);

                    // Ghost chairs are handled in the separate chair pass
                    if (base.EntityManager.HasComponent<CApplianceGhostChair>(occupant))
                    {
                        chairApplianceIds.Add(appliance.ID);
                        continue;
                    }

                    // Apply the same ID overrides as ReallyExport
                    int effectiveId = appliance.ID;
                    int altId     = GetAltId(appliance.ID); // canonical alias (0 if none)
                    int extraData = 0;
                    string rotStr = position.Rotation.ToOrientation().ToString();
                    int rotation = rotStr == "Right" ? 1 : rotStr == "Left" ? 3 : rotStr == "Down" ? 2 : 0;


                    // -----------------------------------------------------------------------------------
                    // ExtraData handling:
                    // -----------------------------------------------------------------------------------
                    // We use extraData to help identify alternatives for things like rotating grabbers,
                    // icecream. We cannot do things based off ID for example as there are mods which also
                    // provide rotating grabbers. Therefore try to do things based on component data,
                    // assuming we never have an item with two things that drive alternatives (we do have
                    // additionalData if we ever need it).
                    // WARNING: The same order of priority needs to be mirrored into the FixUpAppliance,
                    // ReallyExport and ScanGameGrid routines. Search for "ExtraData handling" to find
                    // the places
                    // -----------------------------------------------------------------------------------
                    if (base.EntityManager.HasComponent<CConveyTeleport>(occupant)) {
                        extraData = base.EntityManager.GetComponentData<CConveyTeleport>(occupant).GroupID;
                    } else if (base.EntityManager.HasComponent<CConveyPushRotatable>(occupant)) {
                        extraData = (int) base.EntityManager.GetComponentData<CConveyPushRotatable>(occupant).Target;
                    } else if (base.EntityManager.HasComponent<CVariableProvider>(occupant)) {
                        extraData = base.EntityManager.GetComponentData<CVariableProvider>(occupant).Current;
                    }

                    // -----------------------------------------------------------------------------------
                    // AdditionalData handling:  In ReallyExport and also needed in ScanGameGrid during import
                    // -----------------------------------------------------------------------------------
                    List<int> adItems = null;
                    if (base.EntityManager.HasComponent<CConveyPushItems>(occupant))
                    {
                        var sgData = base.EntityManager.GetComponentData<CConveyPushItems>(occupant);
                        KitchenData.ItemList il = sgData.SpecificComponents;
                        if (il.Count > 0)
                        {
                            adItems = new List<int>();
                            for (int i = 0; i < il.Count; i++)
                                adItems.Add(il[i]);
                        }
                    }
                    if (base.EntityManager.HasComponent<CBlueprintStore>(occupant))
                    {
                        var bpData = base.EntityManager.GetComponentData<CBlueprintStore>(occupant);
                        adItems = new List<int> {
                            bpData.ApplianceID,
                            bpData.HasBeenCopied ? 1 : 0,
                            (int)bpData.Price
                        };
                    }
                    // Frozen prep stations - [ProvidedItem] (mirrors ReallyExport)
                    if (base.EntityManager.HasComponent<CItemProvider>(occupant))
                    {
                        var ipData = base.EntityManager.GetComponentData<CItemProvider>(occupant);
                        if (ipData.Available > 0 && ipData.DefaultProvidedItem == 0)
                            adItems = new List<int> { ipData.ProvidedItem };
                    }
                    // Freezers - [HeldItemID] (mirrors ReallyExport)
                    if (adItems == null && TryGetHeldItemId(occupant, out int heldItemId))
                        adItems = new List<int> { heldItemId };

                    gameAppliances.Add(new GameAppliance {
                        putX = xPos, putY = yPos,
                        worldX = roomW, worldZ = roomH,
                        applianceId = effectiveId,
                        altId     = altId,
                        rotation = rotation,
                        extraData = extraData,
                        additionalData = adItems,
                        entity = occupant
                    });
                    PlateUpTool_Integration.TDbg("Scan game grid ("+xPos+","+yPos+"): rawId="+appliance.ID+" effectiveId="+effectiveId+" altId="+altId+" rot="+rotation+" extra="+extraData);
                }
            }
        }

        // Scan the current game wall layout and verify it matches the imported state.
        // Returns true if compatible, false (with diagnostics logged) if not.
        // door/hatch mismatches are tolerated; extra game walls that the import doesn't mention are ignored.
        private bool VerifyWallLayout(PUTState importedState, Bounds bounds)
        {
            var currentWalls = new Dictionary<string, string>();
            for (float roomH = bounds.max.z; roomH >= bounds.min.z; roomH -= 1f)
            {
                int yPos = 0 - (int)(roomH - bounds.max.z);
                for (float roomW = bounds.min.x; roomW <= bounds.max.x; roomW += 1f)
                {
                    int xPos = (int)(roomW - bounds.min.x);
                    Vector3 gridPos = new Vector3(roomW, 0f, roomH);

                    if (roomW < bounds.max.x)
                    {
                        Vector3 rightCell = gridPos + (Vector3)LayoutHelpers.Directions[3];
                        string feature = checkGridFeatures(gridPos, rightCell);
                        if (feature != null) currentWalls[$"v,{xPos + 1},{yPos}"] = feature;
                    }
                    if (roomH >= bounds.min.z)
                    {
                        Vector3 belowCell = gridPos + (Vector3)LayoutHelpers.Directions[1];
                        string feature = checkGridFeatures(gridPos, belowCell);
                        if (feature != null && !(roomH == bounds.min.z && feature == "wall"))
                            currentWalls[$"h,{xPos},{yPos + 1}"] = feature;
                    }
                }
            }

            var wallMismatches = new List<string>();
            foreach (var kv in importedState.walls)
            {
                currentWalls.TryGetValue(kv.Key, out string currentType);
                bool typesMatch = currentType == kv.Value ||
                    (currentType != null && WallTypesCompatible(kv.Value, currentType));
                if (!typesMatch)
                    wallMismatches.Add($"import has {kv.Key}={kv.Value}, game has {currentType ?? "nothing"}");
            }

            if (wallMismatches.Count > 0)
            {
                PlateUpTool_Integration.TDbg("Import aborted: wall layout does not match (" + wallMismatches.Count + " differences)");
                foreach (var m in wallMismatches) PlateUpTool_Integration.TDbg("  " + m);
                return false;
            }

            PlateUpTool_Integration.TDbg("Wall layout matches (" + currentWalls.Count + " walls)");
            return true;
        }

        // door and hatch are interchangeable: the game auto-converts doors adjacent to appliances into hatches
        private static bool WallTypesCompatible(string a, string b) =>
            (a == "door" || a == "hatch") && (b == "door" || b == "hatch");

        // Return the enum member name for a given appliance value, or null if not found.
        public static string GetApplianceEnumName(int value)
        {
            var t = typeof(KitchenLib.References._ApplianceReferences);
            var name = Enum.GetName(t, value);
            if (name != null) return name;
            // Fallback: handle duplicate values or other cases
            var matches = Enum.GetValues(t)
                              .Cast<object>()
                              .Where(v => Convert.ToInt64(v) == value)
                              .Select(v => Enum.GetName(t, v))
                              .Where(n => n != null)
                              .ToArray();
            return matches.Length > 0 ? matches[0] : null;
        }

        // Look for a feature or calculate walls on the grid between two cells, return a string representing the feature
        private string checkGridFeatures(Vector3 from, Vector3 to)
        {
            CLayoutFeature feature;
            if (TryGetFeature(from, to, out feature))
            {
                PlateUpTool_Integration.TDbg("Found feature between " + from + " and " + to + " of type " + feature.Type);
                switch (feature.Type)
                {
                    case FeatureType.Door: return "door";
                    case FeatureType.DoorReversed: return "door";
                    case FeatureType.FrontDoor: return "door";
                    case FeatureType.EmployeesOnlyDoor: return "door";
                    case FeatureType.LightDoor: return "door";
                    case FeatureType.MissingDoor: return "door";
                    case FeatureType.Hatch: return "hatch";
                    case FeatureType.Generic: return "wall";
                }
            }

            if (TileManager.GetRoom(from) == TileManager.GetRoom(to))
            {
                // Same room - must be no wall or anything
                return null;
            }
            else if (TileManager.CanReach(from, to))
            {
                // Can reach between the rooms but different rooms - hatch
                // Should be handled by code above for features, but just in case.
                return "hatch";
            }
            else
            {
                // Must be a wall
                return "wall";
            }
        }

        // Look for an explicit feature on the grid between two cells
        private bool TryGetFeature(Vector3 from, Vector3 to, out CLayoutFeature feature)
        {
            var EM = base.EntityManager;
            feature = default;
            var buffer = EM.GetBuffer<CLayoutFeature>(base.GetSingletonEntity<SLayout>());
            for (int i = 0; i < buffer.Length; i++)
            {
                var checkedFeature = buffer[i];
                if ((from.IsSameTile(checkedFeature.Tile1) && to.IsSameTile(checkedFeature.Tile2)) ||
                    (from.IsSameTile(checkedFeature.Tile2) && to.IsSameTile(checkedFeature.Tile1)))
                {
                    feature = checkedFeature;
                    return true;
                }
            }
            return false;
        }

        private void UserFeedback(string msg) {
            PlateUpTool_Integration.TDbg("UserFeedback: " + msg);
            // Used to write straight into the host's own menu.  Now PUT_Net decides: it shows the text
            // here (null-safe when no menu is open) and, when this request came from a client, forwards
            // it so that player's menu shows the same thing.
            PUT_Net.NotifyRequester(msg);
        }
    }
}
