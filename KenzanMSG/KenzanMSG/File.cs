using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace KenzanMSG
{
    /// <summary>
    /// Lector / reconstructor de archivos MSG de Yakuza (PS3, big-endian). Soporta Kenzan y Dead Souls.
    ///
    /// Estructura comun (offsets absolutos):
    ///   cabecera   Kenzan: tail ptr en 0x3C, cantidad (u16) en 0x40, grupos en 0x50/0x54.
    ///              Dead Souls (empieza con 20 F7 xx xx, el resto varia): tail ptr en 0x10, cantidad (u16) en 0x0E,
    ///              y opcionalmente (0x08 != 0) una tabla extra de datos entre los textos y la tabla final.
    ///   tabla1 (16 bytes c/u): [X u32][offset subtabla u32][cantidad u16][0x0664 u16][flags u32]
    ///   subtablas (12 bytes c/u): [largo texto u16][nº bloques u8][flag u8][offset texto u32][offset bloques u32]
    ///   bloques (16 bytes c/u) por mensaje: estilo, pausas, colores y marca de fin. La posicion (u16) esta en los
    ///              bytes 6-7 y se mide en CARACTERES VISIBLES (sin etiquetas; "\r\n" y "\n" cuentan 1).
    ///   textos     cadenas terminadas en 0x00 (una cadena vacia ocupa 1 byte).
    ///   final      (alineado a 4) tabla de punteros + nombres/etiquetas.
    ///
    /// Diferencias entre juegos (ver FormatProfile): codigo del bloque de pausa (Kenzan 2/1, Dead Souls 2/0),
    /// del bloque de color (Kenzan 2/7-2/8, Dead Souls 2/4-2/5) y regla para generar las pausas.
    ///
    /// El juego suma la direccion base a los punteros EN MEMORIA, asi que cada offset debe seguir apuntando
    /// donde corresponde. Por eso la reconstruccion regenera bloques, textos y tabla final y actualiza todos
    /// los punteros en vez de volcar texto en una posicion fija.
    /// </summary>
    public class File
    {
        public string GameName { get; set; }
        public string Path { get; set; }
        public string ChangesFolder { get; set; }
        public Encoding FileEncoding { get; set; }

        /// <summary>Formato detectado ("Kenzan" / "DeadSouls") tras llamar a GetSubtitles o RebuildWithSubtitles.</summary>
        public string FormatName { get; private set; } = string.Empty;

        /// <summary>
        /// false (por defecto): "¿" y "¡" se descartan.  true: se reemplazan por un espacio.
        /// </summary>
        public bool InvertedMarksAsSpace { get; set; } = false;

        public File(string gameName, string path, string changesFolder, Encoding encoding)
        {
            GameName = gameName;
            Path = path;
            ChangesFolder = changesFolder;
            FileEncoding = encoding;
        }

        public class Subtitle
        {
            /// <summary>Posicion del registro de 12 bytes de este mensaje (se usa como identificador).</summary>
            public long HeaderPosition { get; set; }
            /// <summary>Offset original del texto (solo informativo, para el .txt exportado).</summary>
            public long Offset { get; set; }
            public string Text { get; set; } = string.Empty;
            public string Translation { get; set; } = string.Empty;
            public bool Loaded { get; set; }
        }

        // ------------------------------------------------------------------
        //  Perfiles de formato
        // ------------------------------------------------------------------
        private sealed class FormatProfile
        {
            public string Name = string.Empty;
            public byte PauseSub;            // bloque de pausa = (2, PauseSub)
            public byte ColorStartSub;       // bloque de inicio de color = (2, ColorStartSub)
            public byte ColorEndSub;         // bloque de fin de color    = (2, ColorEndSub)
            public int TailPtrOffset;        // donde esta el puntero a la tabla final
            public int TailCountOffset;      // donde esta la cantidad de punteros de la tabla final
            public bool TailCountIsU32;
            public bool PausePerChar;        // una pausa por cada signo ("..." = 3 pausas)
            public bool ForceFinalPause;     // pausa final aunque el texto no termine en signo
            public bool TagEndsSentence;     // un signo seguido de <Color..> tambien cierra la frase
        }

        private static readonly FormatProfile KenzanProfile = new()
        {
            Name = "Kenzan",
            PauseSub = 1, ColorStartSub = 7, ColorEndSub = 8,
            TailPtrOffset = 0x3C, TailCountOffset = 0x40, TailCountIsU32 = false,
            PausePerChar = false, ForceFinalPause = true, TagEndsSentence = false
        };

        private static readonly FormatProfile DeadSoulsProfile = new()
        {
            Name = "DeadSouls",
            PauseSub = 0, ColorStartSub = 4, ColorEndSub = 5,
            TailPtrOffset = 0x10, TailCountOffset = 0x0E, TailCountIsU32 = false,
            PausePerChar = true, ForceFinalPause = false, TagEndsSentence = true
        };

        private const int DeadSoulsMagicPrefix = 0x20F7;   // los 2 primeros bytes; los 2 siguientes cambian por archivo

        // ------------------------------------------------------------------
        //  Modelo interno
        // ------------------------------------------------------------------
        private class MsgRecord
        {
            public int Pos;                 // posicion del registro de 12 bytes
            public byte Flag;
            public int TextPtr;
            public int BlocksPtr;
            public byte[] Text = Array.Empty<byte>();
            public List<byte[]> Blocks = new();

            public byte[] NewText = Array.Empty<byte>();
            public List<byte[]> NewBlocks = new();
            public int NewTextPtr;
            public int NewBlocksPtr;
        }

        private class Table1Entry
        {
            public int Pos;
            public uint X;
        }

        private class MsgDocument
        {
            public FormatProfile Profile = KenzanProfile;
            public List<Table1Entry> Table1 = new();
            public List<MsgRecord> Records = new();
            public int TailPtr;
            public List<byte[]> TailStrings = new();
            public bool UsesCrLf;           // el archivo usa "\r\n" para los saltos de linea
            public byte[] Extra = Array.Empty<byte>();   // tabla extra (Dead Souls, header 0x08), se copia tal cual
        }

        // ------------------------------------------------------------------
        //  Helpers big-endian
        // ------------------------------------------------------------------
        private static int U16(byte[] d, int o) => (d[o] << 8) | d[o + 1];

        private static uint U32(byte[] d, int o) =>
            ((uint)d[o] << 24) | ((uint)d[o + 1] << 16) | ((uint)d[o + 2] << 8) | d[o + 3];

        private static void W16(byte[] d, int o, int v)
        {
            d[o] = (byte)(v >> 8);
            d[o + 1] = (byte)v;
        }

        private static void W32(byte[] d, int o, int v)
        {
            d[o] = (byte)(v >> 24);
            d[o + 1] = (byte)(v >> 16);
            d[o + 2] = (byte)(v >> 8);
            d[o + 3] = (byte)v;
        }

        private static byte[] Slice(byte[] d, int start, int len) => d.AsSpan(start, len).ToArray();

        private static bool HasCrLf(byte[] t)
        {
            for (int i = 0; i + 1 < t.Length; i++)
                if (t[i] == 0x0D && t[i + 1] == 0x0A) return true;
            return false;
        }

        // ------------------------------------------------------------------
        //  Parser
        // ------------------------------------------------------------------
        private static MsgDocument ParseDocument(byte[] d)
        {
            if (d.Length < 0x30)
                throw new InvalidDataException("El archivo es demasiado pequeño para ser un MSG de Yakuza.");

            var profile = U16(d, 0) == DeadSoulsMagicPrefix ? DeadSoulsProfile : KenzanProfile;
            var doc = new MsgDocument { Profile = profile };

            // --- localizar tabla1 ---
            int table1Start;
            int expectedTable1 = -1;

            if (profile == KenzanProfile)
            {
                if (d.Length < 0x68)
                    throw new InvalidDataException("El archivo es demasiado pequeño para ser un MSG de Kenzan.");

                int groupTable = (int)U32(d, 0x50);
                int groupCount = U16(d, 0x54);
                if (groupCount == 0 || groupTable < 0 || groupTable + 12 * groupCount > d.Length)
                    throw new InvalidDataException("Tabla de grupos inválida (0x50/0x54).");

                expectedTable1 = 0;
                for (int g = 0; g < groupCount; g++)
                    expectedTable1 += U16(d, groupTable + 12 * g + 6);

                table1Start = (int)U32(d, groupTable + 8);
            }
            else
            {
                // Dead Souls: la tabla1 empieza en el primer registro con la marca 0x0664 en +10
                table1Start = -1;
                for (int q = 0x14; q + 16 <= d.Length; q += 4)
                {
                    if (U16(d, q + 10) == 0x0664) { table1Start = q; break; }
                }
            }

            if (table1Start < 0 || table1Start + 16 > d.Length)
                throw new InvalidDataException("No se encontró la tabla de registros.");

            // --- tabla1 + subtablas ---
            int p = table1Start;
            while (p + 16 <= d.Length && U16(d, p + 10) == 0x0664)
            {
                doc.Table1.Add(new Table1Entry { Pos = p, X = U32(d, p) });

                int subOffset = (int)U32(d, p + 4);
                int count = U16(d, p + 8);

                for (int k = 0; k < count; k++)
                {
                    int q = subOffset + 12 * k;
                    if (q < 0 || q + 12 > d.Length)
                        throw new InvalidDataException($"Registro fuera de rango en 0x{q:X}.");

                    var rec = new MsgRecord
                    {
                        Pos = q,
                        Flag = d[q + 3],
                        TextPtr = (int)U32(d, q + 4),
                        BlocksPtr = (int)U32(d, q + 8)
                    };
                    int length = U16(d, q);
                    int blockCount = d[q + 2];

                    if (rec.TextPtr < 0 || rec.TextPtr + length >= d.Length)
                        throw new InvalidDataException($"Texto fuera de rango en el registro 0x{q:X}.");
                    if (rec.BlocksPtr < 0 || rec.BlocksPtr + 16 * blockCount > d.Length)
                        throw new InvalidDataException($"Bloques fuera de rango en el registro 0x{q:X}.");

                    rec.Text = Slice(d, rec.TextPtr, length);
                    for (int i = 0; i < blockCount; i++)
                        rec.Blocks.Add(Slice(d, rec.BlocksPtr + 16 * i, 16));

                    doc.Records.Add(rec);
                }
                p += 16;
            }

            if (doc.Table1.Count == 0 || (expectedTable1 >= 0 && doc.Table1.Count != expectedTable1))
                throw new InvalidDataException(
                    $"Estructura de tablas no reconocida (formato {profile.Name}, cabecera {d[0]:X2} {d[1]:X2} {d[2]:X2} {d[3]:X2}).");

            doc.UsesCrLf = doc.Records.Any(r => HasCrLf(r.Text));

            // --- tabla final (nombres / etiquetas) ---
            if (d.Length < Math.Max(profile.TailPtrOffset, profile.TailCountOffset) + 4)
                throw new InvalidDataException("Cabecera incompleta.");

            doc.TailPtr = (int)U32(d, profile.TailPtrOffset);
            int tailCount = profile.TailCountIsU32 ? (int)U32(d, profile.TailCountOffset)
                                                   : U16(d, profile.TailCountOffset);
            if (doc.TailPtr < 0 || tailCount < 0 || doc.TailPtr + 4 * tailCount > d.Length)
                throw new InvalidDataException("El puntero a la tabla final apunta fuera del archivo (archivo truncado o dañado).");

            for (int i = 0; i < tailCount; i++)
            {
                int ptr = (int)U32(d, doc.TailPtr + 4 * i);
                if (ptr < 0 || ptr >= d.Length)
                    throw new InvalidDataException("Puntero de la tabla final fuera de rango.");
                int end = Array.IndexOf(d, (byte)0, ptr);
                if (end < 0) throw new InvalidDataException("Cadena final sin terminador.");
                doc.TailStrings.Add(Slice(d, ptr, end - ptr));
            }

            // --- tabla extra opcional (Dead Souls): bytes entre su puntero (0x08) y la tabla final ---
            if (profile == DeadSoulsProfile)
            {
                int extraPtr = (int)U32(d, 0x08);
                if (extraPtr != 0)
                {
                    int textEnd = doc.Records.Count > 0 ? doc.Records.Max(r => r.TextPtr + r.Text.Length + 1) : 0;
                    if (extraPtr < textEnd || extraPtr > doc.TailPtr)
                        throw new InvalidDataException("La tabla extra (0x08) no está entre los textos y la tabla final.");
                    doc.Extra = Slice(d, extraPtr, doc.TailPtr - extraPtr);
                }
            }

            return doc;
        }

        // ------------------------------------------------------------------
        //  API pública
        // ------------------------------------------------------------------

        /// <summary>
        /// Devuelve los mensajes no vacíos en el orden real del archivo.
        /// Lanza InvalidDataException si el archivo no tiene la estructura esperada.
        /// </summary>
        public List<Subtitle> GetSubtitles()
        {
            var doc = ParseDocument(System.IO.File.ReadAllBytes(Path));
            FormatName = doc.Profile.Name;
            var result = new List<Subtitle>();

            foreach (var rec in doc.Records)
            {
                if (rec.Text.Length == 0) continue;
                string text = FileEncoding.GetString(rec.Text);
                result.Add(new Subtitle
                {
                    HeaderPosition = rec.Pos,
                    Offset = rec.TextPtr,
                    Text = text,
                    Translation = text,
                    Loaded = true
                });
            }
            return result;
        }

        /// <param name="tailNameReplacements">
        /// Opcional: reemplazos para los nombres de la tabla final (p. ej. "Pawn Shop Owner" -> "Prestamista").
        /// Las etiquetas internas (Talk_Yes, TlkMShop_seiza_no...) no se tocan salvo que las incluyas.
        /// </param>
        public void RebuildWithSubtitles(string outputFolder, List<Subtitle> subtitles,
                                         Dictionary<string, string>? tailNameReplacements = null)
        {
            var outputPath = System.IO.Path.Combine(outputFolder, System.IO.Path.GetFileName(Path));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outputPath)!);

            byte[] original = System.IO.File.ReadAllBytes(Path);
            bool sameFile = string.Equals(System.IO.Path.GetFullPath(Path),
                                          System.IO.Path.GetFullPath(outputPath),
                                          StringComparison.OrdinalIgnoreCase);

            if (subtitles == null || subtitles.Count == 0)
            {
                if (!sameFile) System.IO.File.Copy(Path, outputPath, true);
                return;
            }

            var doc = ParseDocument(original);
            var profile = doc.Profile;
            FormatName = profile.Name;
            if (doc.Records.Count == 0)
            {
                if (!sameFile) System.IO.File.Copy(Path, outputPath, true);
                return;
            }
            var byPos = subtitles.GroupBy(s => s.HeaderPosition).ToDictionary(g => g.Key, g => g.First());

            // 1) Texto nuevo + bloques regenerados para cada mensaje modificado
            foreach (var rec in doc.Records)
            {
                rec.NewText = rec.Text;
                rec.NewBlocks = rec.Blocks;

                if (byPos.TryGetValue(rec.Pos, out var sub) && !string.IsNullOrEmpty(sub.Translation))
                {
                    // Saltos de linea con la misma convención que el archivo ("\r\n" o "\n")
                    string tr = sub.Translation.Replace("\r\n", "\n");
                    bool crlf = HasCrLf(rec.Text) || (doc.UsesCrLf && Array.IndexOf(rec.Text, (byte)0x0A) < 0);
                    if (crlf) tr = tr.Replace("\n", "\r\n");

                    byte[] newBytes = FileEncoding.GetBytes(MakeEncodable(tr));
                    if (!newBytes.AsSpan().SequenceEqual(rec.Text))
                    {
                        rec.NewText = newBytes;
                        rec.NewBlocks = RemapBlocks(rec, newBytes, profile);
                    }
                }

                if (rec.NewText.Length > ushort.MaxValue)
                    throw new InvalidDataException($"El mensaje en 0x{rec.Pos:X} supera los 65535 bytes.");
                if (rec.NewBlocks.Count > byte.MaxValue)
                    throw new InvalidDataException($"El mensaje en 0x{rec.Pos:X} tiene demasiados bloques.");
            }

            // 2) Ensamblado: [cabecera+tablas originales][bloques][textos][pad][tabla final]
            int blocksStart = doc.Records.Min(r => r.BlocksPtr);
            int recordsEnd = doc.Records.Max(r => r.Pos) + 12;
            if (blocksStart < recordsEnd || blocksStart > original.Length)
                throw new InvalidDataException("La región de bloques no está donde se esperaba.");

            var ms = new MemoryStream();
            ms.Write(original, 0, blocksStart);

            foreach (var rec in doc.Records)
            {
                rec.NewBlocksPtr = (int)ms.Position;
                foreach (var b in rec.NewBlocks) ms.Write(b, 0, 16);
            }

            int textStart = (int)ms.Position;
            foreach (var rec in doc.Records)
            {
                rec.NewTextPtr = (int)ms.Position;
                ms.Write(rec.NewText, 0, rec.NewText.Length);
                ms.WriteByte(0x00);
            }

            while (ms.Position % 4 != 0) ms.WriteByte(0x00);

            int extraPtr = 0;
            if (doc.Extra.Length > 0)
            {
                while (ms.Position % 16 != 0) ms.WriteByte(0x00);   // la tabla extra son datos de 16 bytes: se alinea a 16
                extraPtr = (int)ms.Position;
                ms.Write(doc.Extra, 0, doc.Extra.Length);
                while (ms.Position % 4 != 0) ms.WriteByte(0x00);
            }

            int tailPtr = (int)ms.Position;
            var tailStrings = doc.TailStrings.Select(s =>
            {
                if (tailNameReplacements != null &&
                    tailNameReplacements.TryGetValue(FileEncoding.GetString(s), out var rep))
                    return FileEncoding.GetBytes(MakeEncodable(rep));
                return s;
            }).ToList();

            int stringPos = tailPtr + 4 * tailStrings.Count;
            var ptrBytes = new byte[4];
            foreach (var s in tailStrings)
            {
                W32(ptrBytes, 0, stringPos);
                ms.Write(ptrBytes, 0, 4);
                stringPos += s.Length + 1;
            }
            foreach (var s in tailStrings)
            {
                ms.Write(s, 0, s.Length);
                ms.WriteByte(0x00);
            }

            byte[] result = ms.ToArray();

            // 3) Parcheo de punteros / longitudes
            foreach (var rec in doc.Records)
            {
                W16(result, rec.Pos, rec.NewText.Length);          // largo SIN el terminador
                result[rec.Pos + 2] = (byte)rec.NewBlocks.Count;
                result[rec.Pos + 3] = rec.Flag;
                W32(result, rec.Pos + 4, rec.NewTextPtr);
                W32(result, rec.Pos + 8, rec.NewBlocksPtr);
            }
            foreach (var t in doc.Table1)
            {
                // En algunos MSG este campo apunta al inicio del texto; si vale 0 se deja en 0.
                if (t.X != 0) W32(result, t.Pos, textStart);
            }
            W32(result, profile.TailPtrOffset, tailPtr);
            if (extraPtr != 0) W32(result, 0x08, extraPtr);

            // 4) Escritura segura (con copia de respaldo la primera vez)
            if (sameFile)
            {
                var bak = outputPath + ".bak";
                if (!System.IO.File.Exists(bak)) System.IO.File.Copy(Path, bak);
            }

            string tempPath = outputPath + ".tmp";
            if (System.IO.File.Exists(tempPath)) System.IO.File.Delete(tempPath);
            System.IO.File.WriteAllBytes(tempPath, result);
            if (System.IO.File.Exists(outputPath)) System.IO.File.Delete(outputPath);
            System.IO.File.Move(tempPath, outputPath);
        }

        // ------------------------------------------------------------------
        //  Regeneración de bloques (pausas, colores, posiciones)
        // ------------------------------------------------------------------

        private static bool IsPause(byte[] b, FormatProfile prof) => b[0] == 2 && b[1] == prof.PauseSub;
        private static int BlockPos(byte[] b) => (b[6] << 8) | b[7];

        private static byte[] WithPos(byte[] b, int pos)
        {
            var c = (byte[])b.Clone();
            c[6] = (byte)(pos >> 8);
            c[7] = (byte)pos;
            return c;
        }

        private static byte[] MakePause(int pos, byte type, FormatProfile prof)
        {
            var b = new byte[16];
            b[0] = 2; b[1] = prof.PauseSub; b[3] = type;
            b[6] = (byte)(pos >> 8); b[7] = (byte)pos;
            return b;
        }

        /// <summary>
        /// Texto tal como lo cuenta el juego: sin etiquetas &lt;...&gt; y con "\r\n" = 1 carácter.
        /// Opcionalmente devuelve las posiciones visibles donde empieza una etiqueta.
        /// </summary>
        private static string VisibleText(string raw, HashSet<int>? tagStarts = null)
        {
            var sb = new StringBuilder(raw.Length);
            int i = 0;
            while (i < raw.Length)
            {
                if (raw[i] == '<')
                {
                    int e = raw.IndexOf('>', i);
                    if (e > i)
                    {
                        tagStarts?.Add(sb.Length);
                        i = e + 1;
                        continue;
                    }
                }
                if (raw[i] == '\r' && i + 1 < raw.Length && raw[i + 1] == '\n') { i++; continue; }
                sb.Append(raw[i]);
                i++;
            }
            return sb.ToString();
        }

        private static bool AllDots(string v, int from, int to)
        {
            for (int k = from; k <= to; k++) if (v[k] != '.') return false;
            return true;
        }

        private static bool IsPunct(char c) => c == '.' || c == ',' || c == '?' || c == '!';

        private static readonly HashSet<string> Abbreviations = new()
        {
            "mr.", "mrs.", "ms.", "dr.", "jr.", "sr.", "sra.", "srta.", "dra.", "lic.", "ud.", "uds."
        };

        /// <summary>El punto en 'dot' cierra una abreviatura ("Mr.", "Sr.") y no una frase.</summary>
        private static bool IsAbbreviation(string v, int dot)
        {
            int st = 0;
            for (int k = dot - 1; k >= 0; k--)
                if (v[k] == ' ' || v[k] == '\n') { st = k + 1; break; }
            string word = v.Substring(st, dot - st + 1).TrimStart('"', '(', '\'').ToLowerInvariant();
            return Abbreviations.Contains(word);
        }

        /// <summary>
        /// Pausas segun el formato:
        ///  - signo (.,?!) seguido de espacio, salto de línea o fin de texto (en Dead Souls también si sigue
        ///    una etiqueta &lt;Color&gt;). Coma = 0x0A (corta), resto = 0x14 (larga).
        ///  - Dead Souls: "..." = una pausa por cada punto (3); cualquier otro grupo ("?!", "!!") = una sola pausa
        ///    al final del grupo; se omiten abreviaturas (Mr., Sr.).
        ///  - Kenzan: una pausa por grupo de signos y siempre una pausa final.
        /// (Verificado: reproduce exactamente los bloques del MSG inglés oficial de Dead Souls y 102 de 104
        ///  mensajes con pausas del MSG inglés de Kenzan.)
        /// </summary>
        private static List<(int pos, byte type)> GeneratePauses(string raw, FormatProfile prof)
        {
            var tagStarts = new HashSet<int>();
            string v = VisibleText(raw, tagStarts);

            bool NextOk(int k) =>
                k == v.Length || v[k] == ' ' || v[k] == '\n' || (prof.TagEndsSentence && tagStarts.Contains(k));

            var res = new List<(int pos, byte type)>();
            int i = 0;
            while (i < v.Length)
            {
                if (IsPunct(v[i]))
                {
                    int j = i;
                    while (j + 1 < v.Length && IsPunct(v[j + 1])) j++;

                    if (NextOk(j + 1))
                    {
                        if (i == j && v[i] == '.' && IsAbbreviation(v, i))
                        {
                            i = j + 1;
                            continue;
                        }

                        if (prof.PausePerChar && AllDots(v, i, j))
                        {
                            for (int k = i; k <= j; k++)
                                res.Add((k + 1, v[k] == ',' ? (byte)0x0A : (byte)0x14));
                        }
                        else
                        {
                            res.Add((j + 1, v[j] == ',' ? (byte)0x0A : (byte)0x14));
                        }
                    }
                    i = j + 1;
                }
                else i++;
            }

            if (prof.ForceFinalPause && (res.Count == 0 || res[res.Count - 1].pos != v.Length))
                res.Add((v.Length, 0x14));
            return res;
        }

        /// <summary>Posición visible de cada etiqueta &lt;Color:...&gt; (inicio, o &lt;Color:Default&gt; = fin).</summary>
        private static List<(bool isStart, int pos)> ColorTagPositions(string s)
        {
            var res = new List<(bool isStart, int pos)>();
            int vis = 0, i = 0;
            while (i < s.Length)
            {
                if (s[i] == '<')
                {
                    int e = s.IndexOf('>', i);
                    if (e > i)
                    {
                        string tag = s.Substring(i, e - i + 1);
                        if (tag.StartsWith("<Color", StringComparison.Ordinal))
                            res.Add((tag != "<Color:Default>", vis));
                        i = e + 1;
                        continue;
                    }
                }
                if (s[i] == '\r' && i + 1 < s.Length && s[i + 1] == '\n') { i++; continue; }
                vis++;
                i++;
            }
            return res;
        }

        private List<byte[]> RemapBlocks(MsgRecord rec, byte[] newBytes, FormatProfile prof)
        {
            string oldS = FileEncoding.GetString(rec.Text);
            string newS = FileEncoding.GetString(newBytes);
            int oldLen = VisibleText(oldS).Length;
            int newLen = VisibleText(newS).Length;

            var pauses = new List<(int idx, byte[] b)>();
            var others = new List<(int idx, byte[] b)>();
            for (int i = 0; i < rec.Blocks.Count; i++)
            {
                if (IsPause(rec.Blocks[i], prof)) pauses.Add((i, rec.Blocks[i]));
                else others.Add((i, rec.Blocks[i]));
            }

            // Solo los mensajes que ya tenían pausas las vuelven a tener
            var newPauses = pauses.Count > 0 ? GeneratePauses(newS, prof) : new List<(int pos, byte type)>();

            // Mapa "límite original -> límite nuevo" (n-ésima pausa del original = n-ésima del nuevo)
            var oldBounds = pauses.Select(p => BlockPos(p.b)).Distinct().OrderBy(x => x).ToList();
            var newBounds = newPauses.Select(p => p.pos).Distinct().OrderBy(x => x).ToList();
            var bmap = new Dictionary<int, int>();
            if (oldBounds.Count == newBounds.Count)
                for (int i = 0; i < oldBounds.Count; i++) bmap[oldBounds[i]] = newBounds[i];

            int MapPos(int p, byte op, byte sub)
            {
                if (p == 0) return 0;
                if (p == oldLen) return newLen;
                if (p > oldLen) return p;                       // no es una posición (parámetro de botones)
                if (bmap.TryGetValue(p, out var m)) return m;
                if (op == 1 && sub == 0x0F) return p;           // bloques de opciones de menú (Kenzan)
                if (oldLen == 0) return 0;
                return Math.Max(0, Math.Min(newLen, (int)Math.Round(p * (double)newLen / oldLen)));
            }

            // Colores: posición real de cada etiqueta en el texto nuevo
            var ctags = ColorTagPositions(newS);
            var cblk = others.Where(o => o.b[0] == 2 && (o.b[1] == prof.ColorStartSub || o.b[1] == prof.ColorEndSub)).ToList();
            var cmap = new Dictionary<int, int>();
            if (ctags.Count == cblk.Count)
            {
                bool sameKinds = true;
                for (int k = 0; k < ctags.Count; k++)
                    if (ctags[k].isStart != (cblk[k].b[1] == prof.ColorStartSub)) { sameKinds = false; break; }
                if (sameKinds)
                    for (int k = 0; k < ctags.Count; k++) cmap[cblk[k].idx] = ctags[k].pos;
            }

            // Bloques no-pausa: se conserva su orden original, solo cambia la posición
            var items = new List<(int pos, bool before, byte[] b)>();
            foreach (var (i, b) in others)
            {
                int op = BlockPos(b);
                bool before = pauses.Any(pp => BlockPos(pp.b) == op && pp.idx > i);
                int np = cmap.TryGetValue(i, out var cp) ? cp : MapPos(op, b[0], b[1]);
                items.Add((np, before, WithPos(b, np)));
            }

            // Se intercalan las pausas nuevas respetando el orden relativo que tenían en el original
            var pend = newPauses.Select(p => (pos: p.pos, block: MakePause(p.pos, p.type, prof))).ToList();
            var result = new List<byte[]>();
            int pi = 0;
            foreach (var item in items)
            {
                while (pi < pend.Count &&
                       (pend[pi].pos < item.pos || (pend[pi].pos == item.pos && !item.before)))
                {
                    result.Add(pend[pi].block);
                    pi++;
                }
                result.Add(item.b);
            }
            while (pi < pend.Count) result.Add(pend[pi++].block);

            return result;
        }

        // ------------------------------------------------------------------
        //  Caracteres que el juego no puede mostrar (sin UTF-8 extendido)
        // ------------------------------------------------------------------
        private bool IsEncodable(char c)
        {
            var s = c.ToString();
            return FileEncoding.GetString(FileEncoding.GetBytes(s)) == s;
        }

        /// <summary>
        /// Convierte el texto a lo que el juego puede mostrar:
        ///   á é í ó ú ü (y mayúsculas) -> a e i o u u        ñ Ñ ¥ -> \  (la fuente dibuja la ñ en el slot del yen)
        ///   ¿ ¡ -> se descartan (o un espacio si InvertedMarksAsSpace = true)
        ///   comillas/rayas tipográficas -> ASCII, … -> ...
        /// Los caracteres que cp932 sí puede codificar (ASCII, japonés, iconos como ⑮) no se tocan.
        /// Cualquier otro carácter sin equivalente se convierte en '?'.
        /// </summary>
        private string MakeEncodable(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int idx = 0; idx < s.Length; idx++)
            {
                char ch = s[idx];

                switch (ch)
                {
                    case '¿':
                    case '¡':
                        if (InvertedMarksAsSpace) sb.Append(' ');
                        continue;
                    case 'ñ':
                    case 'Ñ':
                    case '¥':
                        sb.Append('\\');
                        continue;
                    case '“':
                    case '”':
                    case '„':
                    case '«':
                    case '»':
                        sb.Append('"');
                        continue;
                    case '‘':
                    case '’':
                    case '‚':
                        sb.Append('\'');
                        continue;
                    case '–':
                    case '—':
                    case '―':
                        sb.Append('-');
                        continue;
                    case '…':
                        sb.Append("...");
                        continue;
                }

                if (char.IsSurrogate(ch))
                {
                    // emoji u otros caracteres fuera del BMP: un solo '?'
                    if (char.IsHighSurrogate(ch) && idx + 1 < s.Length && char.IsLowSurrogate(s[idx + 1])) idx++;
                    sb.Append('?');
                    continue;
                }

                if (IsEncodable(ch)) { sb.Append(ch); continue; }

                // Quitar tildes/diéresis: é -> e, ü -> u, ª -> a ...
                var stripped = new StringBuilder();
                foreach (char c2 in ch.ToString().Normalize(NormalizationForm.FormKD))
                {
                    if (CharUnicodeInfo.GetUnicodeCategory(c2) == UnicodeCategory.NonSpacingMark) continue;
                    stripped.Append(c2);
                }

                string r = stripped.ToString();
                if (r.Length > 0 && r.All(IsEncodable)) sb.Append(r);
                else sb.Append('?');
            }
            return sb.ToString();
        }
    }
}
