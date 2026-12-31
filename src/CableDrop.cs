// CableDrop: receives files from another computer's web browser over an Ethernet cable.
// Written for the C# 5 compiler that ships with Windows, so it builds with nothing installed.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("CableDrop")]
[assembly: AssemblyProduct("CableDrop")]
[assembly: AssemblyVersion("1.1.0.0")]
// Opts in to modern .NET path handling, needed for paths over 260 characters.
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

class HttpError : Exception
{
    public readonly int Status;
    public HttpError(int status, string message) : base(message) { Status = status; }
}

class Upload
{
    public string Part, Folder;
    public string[] Segments;
    public long Size, Received, Mtime;
    public FileStream Stream;
    public SHA256 Hash; // of every piece that passed its checksum, in order
    public bool Closed;
}

// A saved file, and whether reading it back from disk gave the same SHA-256 as what was sent.
class ReceivedFile
{
    public string Name, Path, Folder;
    public long Size, Mtime;
    public DateTime ReceivedUtc;
    public byte[] Expected;
    public const string Checking = "Checking...";
    public string Verdict = Checking, Detail = "Reading the saved file back to compare it with what was sent.";
}

class Session
{
    public string Folder; // created when the first file arrives
    public readonly Dictionary<string, Upload> Active = new Dictionary<string, Upload>();
    public readonly HashSet<string> Finished = new HashSet<string>();
}

class Connection
{
    public TcpClient Client;
    public bool SignedIn;
    public DateTime Deadline;
    public void Allow(int seconds) { Deadline = DateTime.UtcNow.AddSeconds(seconds); }
}

class Server
{
    const int MaxChunk = 8 * 1024 * 1024;
    const int MaxConnections = 32;
    const int StrangerSeconds = 20, SenderSeconds = 120; // longest a single request may take to arrive
    const string PartFolder = ".cabledrop-partial";
    const string ManifestFile = "CableDrop-Manifest.csv";
    const string ManifestHeader = "RelativePath,SizeBytes,SourceModifiedUtc,ReceivedUtc,VerifiedUtc,ExpectedSha256,ActualSha256,Verdict,Detail";

    readonly object gate = new object();
    readonly object manifestGate = new object();
    readonly Dictionary<string, Session> sessions = new Dictionary<string, Session>();
    readonly byte[] page;
    TcpListener listener;
    readonly List<Connection> open = new List<Connection>(); // oldest first
    readonly System.Threading.Timer reaper;
    int partNumber, wrongCodes;
    DateTime lockedUntil = DateTime.MinValue;
    string saveTo;

    public string Code;
    public int Port;
    public long FilesDone, BytesDone;
    public volatile string CurrentFile = "", LastProblem = "";
    public volatile bool MarkFailed;

    // Manifest rows that are not on disk yet: the transfer folder and the row. They wait here while the manifest can't be
    // written, for example because it is open in Excel.
    readonly List<KeyValuePair<string, string>> waitingRows = new List<KeyValuePair<string, string>>();
    public volatile int RowsWaiting;
    public volatile string RowsWaitingWhy = "";
    bool ended;
    long lastActivityTicks = DateTime.MinValue.Ticks;
    public DateTime LastActivity
    {
        get { return new DateTime(Interlocked.Read(ref lastActivityTicks), DateTimeKind.Utc); }
        set { Interlocked.Exchange(ref lastActivityTicks, value.Ticks); }
    }

    readonly List<ReceivedFile> received = new List<ReceivedFile>();
    readonly BlockingCollection<ReceivedFile> toVerify = new BlockingCollection<ReceivedFile>();

    public Server(string saveTo, string code)
    {
        this.saveTo = saveTo;
        Code = code ?? NewCode();
        reaper = new System.Threading.Timer(delegate { CloseConnections(c => DateTime.UtcNow > c.Deadline); }, null, 1000, 1000);
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("page.html"))
        using (var m = new MemoryStream()) { s.CopyTo(m); page = m.ToArray(); }
        // One file at a time, so checking never competes with itself for the disk.
        new Thread(() =>
        {
            while (true)
            {
                ReceivedFile r;
                if (toVerify.TryTake(out r, 2000)) Verify(r);
                else if (RowsWaiting > 0) WriteManifests();
            }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
    }

    // Copies, so the window can read them while files are still arriving.
    public ReceivedFile[] Received()
    {
        lock (received) return received.Select(r => new ReceivedFile { Name = r.Name, Size = r.Size, Verdict = r.Verdict, Detail = r.Detail }).ToArray();
    }

    static string ToHex(byte[] bytes)
    {
        if (bytes == null) return "";
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }

    static string CsvField(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    // The same on every PC. Finnish Windows, for one, would otherwise write 14.05.09.
    static string IsoTime(DateTime utc) { return utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture); }

    static string FormatSourceMtime(long mtimeMs)
    {
        if (mtimeMs <= 0) return "";
        try { return IsoTime(new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(mtimeMs)); }
        catch (ArgumentException) { return ""; }
    }

    void EnsureManifestHeader(string folder)
    {
        lock (manifestGate)
        {
            try { AddRows(Path.Combine(folder, ManifestFile), ""); }
            catch (IOException e) { LastProblem = "Could not create transfer manifest: " + e.Message; }
            catch (UnauthorizedAccessException e) { LastProblem = "Could not create transfer manifest: " + e.Message; }
        }
    }

    // Adds rows to a manifest, all or none, and starts it with the header if it is new.
    static void AddRows(string path, string rows)
    {
        using (var f = new FileStream(Long(path), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
        {
            long end = f.Length;
            // The mark at the start tells Excel that the file is UTF-8.
            var bytes = new UTF8Encoding(false).GetBytes((end == 0 ? "\uFEFF" + ManifestHeader + "\r\n" : "") + rows);
            try { f.Position = end; f.Write(bytes, 0, bytes.Length); f.Flush(); }
            catch (IOException) { f.SetLength(end); throw; }
        }
    }

    void QueueRow(ReceivedFile r, string actualHex, string verdict, string detail)
    {
        string row = string.Join(",", new[] {
            CsvField(r.Name),
            r.Size.ToString(CultureInfo.InvariantCulture),
            FormatSourceMtime(r.Mtime),
            IsoTime(r.ReceivedUtc),
            IsoTime(DateTime.UtcNow),
            ToHex(r.Expected),
            actualHex,
            CsvField(verdict),
            CsvField(detail)
        }) + "\r\n";
        lock (manifestGate) { waitingRows.Add(new KeyValuePair<string, string>(r.Folder, row)); RowsWaiting = waitingRows.Count; }
    }

    // Writes the rows that are waiting. Those of a manifest that can't be written now stay for the next try.
    void WriteManifests()
    {
        lock (manifestGate)
        {
            string why = "";
            foreach (string folder in waitingRows.Select(w => w.Key).Distinct().ToList())
            {
                try
                {
                    AddRows(Path.Combine(folder, ManifestFile), string.Concat(waitingRows.Where(w => w.Key == folder).Select(w => w.Value)));
                    waitingRows.RemoveAll(w => w.Key == folder);
                }
                catch (IOException e) { why = (e.HResult & 0xFFFF) == 32 ? "It is open in another program, such as Excel. Close it there." : e.Message; }
                catch (UnauthorizedAccessException e) { why = e.Message; }
            }
            RowsWaiting = waitingRows.Count;
            RowsWaitingWhy = why;
        }
    }

    // Called when the window closes, so that nothing that arrived is missing from the record: files whose check has not
    // finished are listed as not checked, and rows that still can't be added go into a second manifest.
    public void FinishManifests()
    {
        lock (received)
        {
            foreach (var r in received.Where(r => r.Verdict == ReceivedFile.Checking))
            {
                r.Verdict = "Not checked";
                r.Detail = "CableDrop was closed before this file was checked.";
                QueueRow(r, "", r.Verdict, r.Detail);
            }
        }
        WriteManifests();
        lock (manifestGate)
        {
            foreach (var rows in waitingRows.GroupBy(w => w.Key))
                for (int i = 2; i < 100; i++)
                {
                    string path = Path.Combine(rows.Key, Path.GetFileNameWithoutExtension(ManifestFile) + " (" + i + ").csv");
                    if (File.Exists(Long(path))) continue;
                    try { AddRows(path, string.Concat(rows.Select(w => w.Value))); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    break;
                }
        }
    }

    void Verify(ReceivedFile r)
    {
        string actualHex = "";
        string verdict, detail;
        try
        {
            using (var f = new FileStream(Long(r.Path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
            using (var h = new SHA256CryptoServiceProvider())
            {
                long actualLength = f.Length;
                byte[] actual = h.ComputeHash(f);
                actualHex = ToHex(actual);
                if (actualLength != r.Size) { verdict = "Failed"; detail = "The saved file is " + actualLength.ToString("N0") + " bytes, but " + r.Size.ToString("N0") + " were sent. Send it again."; }
                else if (!actual.SequenceEqual(r.Expected)) { verdict = "Failed"; detail = "The saved file does not match what was sent (expected SHA-256 " + ToHex(r.Expected) + ", got " + actualHex + "). Send it again."; }
                else { verdict = "Verified"; detail = "The saved file matches what was sent (SHA-256: " + actualHex + ")."; }
            }
        }
        catch (FileNotFoundException) { verdict = "Not checked"; detail = "The file was moved or deleted before it could be checked."; }
        catch (DirectoryNotFoundException) { verdict = "Not checked"; detail = "The file was moved or deleted before it could be checked."; }
        catch (IOException e) { verdict = "Not checked"; detail = "Could not read the file back: " + e.Message; }
        catch (UnauthorizedAccessException e) { verdict = "Not checked"; detail = "Could not read the file back: " + e.Message; }
        lock (received)
        {
            if (r.Verdict != ReceivedFile.Checking) return; // already recorded, because the window closed
            r.Verdict = verdict;
            r.Detail = detail;
            QueueRow(r, actualHex, verdict, detail);
        }
        WriteManifests();
    }

    public string SaveTo
    {
        get { lock (gate) return saveTo; }
        set { lock (gate) { saveTo = value; MarkFailed = false; foreach (var s in sessions.Values) s.Folder = null; } }
    }

    public int ActiveCount { get { lock (gate) return sessions.Values.Sum(s => s.Active.Count); } }
    public bool Connected { get { lock (gate) return sessions.Count > 0; } }

    static byte[] RandomBytes(int n)
    {
        var b = new byte[n];
        using (var r = new RNGCryptoServiceProvider()) r.GetBytes(b);
        return b;
    }
    static string NewCode() { return (BitConverter.ToUInt32(RandomBytes(4), 0) % 1000000).ToString("D6"); }

    // ---- listening

    public void Start(IPAddress ip, int[] ports)
    {
        Stop();
        Exception last = null;
        foreach (int p in ports)
        {
            try
            {
                var l = new TcpListener(ip, p);
                l.ExclusiveAddressUse = true;
                l.Start();
                listener = l;
                Port = p;
                new Thread(() => AcceptLoop(l)) { IsBackground = true }.Start();
                return;
            }
            catch (SocketException e) { last = e; }
        }
        throw last;
    }

    public void Stop()
    {
        if (listener == null) return;
        listener.Stop();
        listener = null;
        CloseConnections(c => true);
    }

    void CloseConnections(Func<Connection, bool> which)
    {
        List<Connection> doomed;
        lock (open)
        {
            doomed = open.Where(which).ToList();
            foreach (var c in doomed) open.Remove(c);
        }
        foreach (var c in doomed) c.Client.Close();
    }

    void AcceptLoop(TcpListener l)
    {
        while (true)
        {
            TcpClient c;
            try { c = l.AcceptTcpClient(); }
            catch (Exception) { if (l != listener) return; Thread.Sleep(200); continue; }
            var conn = new Connection { Client = c };
            conn.Allow(StrangerSeconds);
            Connection evicted = null;
            lock (open)
            {
                if (open.Count >= MaxConnections)
                {
                    // Full: drop whoever has waited longest without signing in, or else the newcomer.
                    evicted = open.FirstOrDefault(o => !o.SignedIn) ?? conn;
                    open.Remove(evicted);
                }
                if (evicted != conn) open.Add(conn);
            }
            if (evicted != null) evicted.Client.Close();
            if (evicted == conn) continue;
            new Thread(() =>
            {
                try { Serve(conn); }
                catch (Exception) { } // the browser retries dropped connections
                finally { c.Close(); lock (open) open.Remove(conn); }
            }) { IsBackground = true }.Start();
        }
    }

    // ---- HTTP

    void Serve(Connection conn)
    {
        conn.Client.NoDelay = true;
        var net = conn.Client.GetStream();
        net.WriteTimeout = 60000;
        var input = new BufferedStream(net, 65536);
        while (HandleRequest(conn, input, net)) conn.Allow(conn.SignedIn ? SenderSeconds : StrangerSeconds);
    }

    static string ReadLine(Stream s, ref int budget)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b = s.ReadByte();
            if (b < 0) return null;
            if (--budget < 0) throw new IOException("headers too large");
            if (b == '\n') return sb.ToString().TrimEnd('\r');
            sb.Append((char)b);
        }
    }

    bool HandleRequest(Connection conn, Stream input, Stream output)
    {
        int budget = 131072;
        string line = ReadLine(input, ref budget);
        if (line == null) return false;
        string[] first = line.Split(' ');
        if (first.Length != 3) return false;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            line = ReadLine(input, ref budget);
            if (line == null) return false;
            if (line == "") break;
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
        }

        string[] target = first[1].Split(new[] { '?' }, 2);
        string method = first[0], path = target[0];
        bool bodyRead = false;
        try
        {
            if (method == "GET")
            {
                if (path != "/") throw new HttpError(404, "Not found");
                Reply(output, 200, "text/html; charset=utf-8", page, false);
                return false;
            }
            if (method != "POST") throw new HttpError(405, "Not supported");

            string text;
            int length;
            if (!headers.TryGetValue("Content-Length", out text) || !int.TryParse(text, out length) || length < 0)
                throw new HttpError(411, "Missing length");

            // Nothing is kept from anyone who has not signed in.
            Session session = null;
            if (path == "/login") { if (length > 64) throw new HttpError(413, "Too large"); }
            else
            {
                string token;
                headers.TryGetValue("X-Token", out token);
                bool known;
                lock (gate) known = token != null && sessions.TryGetValue(token, out session);
                if (!known)
                {
                    // Read and drop the piece first: closing early looks like a lost cable to the
                    // browser, so it would never learn that it must sign in again.
                    var scrap = new byte[65536];
                    for (int left = Math.Min(length, MaxChunk); left > 0; )
                    {
                        int r = input.Read(scrap, 0, Math.Min(left, scrap.Length));
                        if (r <= 0) return false;
                        left -= r;
                    }
                    throw new HttpError(401, "Not connected");
                }
                if (length > MaxChunk) throw new HttpError(413, "Too large");
                conn.SignedIn = true;
                conn.Allow(SenderSeconds);
            }

            string expect;
            if (headers.TryGetValue("Expect", out expect))
            {
                var go = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                output.Write(go, 0, go.Length);
            }
            var body = new byte[length];
            for (int got = 0; got < length; )
            {
                int r = input.Read(body, got, length - got);
                if (r <= 0) return false;
                got += r;
            }
            bodyRead = true;
            conn.Deadline = DateTime.MaxValue; // saving to a slow disk is not the sender's fault

            var query = ParseQuery(target.Length > 1 ? target[1] : "");
            string answer;
            if (path == "/login") answer = Login(Encoding.UTF8.GetString(body));
            else if (path == "/put") answer = Put(session, query, body);
            else if (path == "/cancel") answer = Cancel(session, query);
            else throw new HttpError(404, "Not found");
            Reply(output, 200, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(answer), true);
            return true;
        }
        catch (HttpError e)
        {
            Reply(output, e.Status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(e.Message), bodyRead);
            return bodyRead;
        }
    }

    static Dictionary<string, string> ParseQuery(string q)
    {
        var d = new Dictionary<string, string>();
        if (string.IsNullOrEmpty(q)) return d;
        foreach (var pair in q.Split('&'))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
            {
                try { d[pair.Substring(0, eq)] = Uri.UnescapeDataString(pair.Substring(eq + 1)); }
                catch (UriFormatException) { throw new HttpError(400, "Bad request"); }
            }
        }
        return d;
    }

    static void Reply(Stream output, int status, string type, byte[] body, bool keepAlive)
    {
        string head = "HTTP/1.1 " + status + (status == 200 ? " OK" : " Error") +
            "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length +
            "\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nConnection: " +
            (keepAlive ? "keep-alive" : "close") + "\r\n\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        output.Write(headBytes, 0, headBytes.Length);
        if (body.Length > 0) output.Write(body, 0, body.Length);
    }

    // ---- actions

    string Login(string code)
    {
        lock (gate)
        {
            if (DateTime.UtcNow < lockedUntil) throw new HttpError(429, "Too many wrong codes. Wait 30 seconds, then try the new code.");
            if (code != Code)
            {
                if (++wrongCodes >= 5)
                {
                    wrongCodes = 0;
                    Code = NewCode();
                    lockedUntil = DateTime.UtcNow.AddSeconds(30);
                }
                throw new HttpError(403, "That code is not right. Check the code shown on the other PC.");
            }
            wrongCodes = 0;
            string token = BitConverter.ToString(RandomBytes(16)).Replace("-", "");
            sessions[token] = new Session();
            return token;
        }
    }

    static long Number(Dictionary<string, string> q, string key)
    {
        string s; long v;
        if (!q.TryGetValue(key, out s) || !long.TryParse(s, out v) || v < 0) throw new HttpError(400, "Bad " + key);
        return v;
    }

    string Put(Session session, Dictionary<string, string> q, byte[] body)
    {
        string id, path;
        if (!q.TryGetValue("id", out id) || !q.TryGetValue("path", out path)) throw new HttpError(400, "Bad request");
        long size = Number(q, "size"), offset = Number(q, "offset");
        if (Number(q, "crc") != Crc32(body)) throw new HttpError(422, "was damaged on the way");

        Upload u;
        try
        {
            bool needBegin = false;
            lock (gate)
            {
                if (session.Finished.Contains(id)) return "done"; // our earlier reply was lost
                if (!session.Active.TryGetValue(id, out u))
                {
                    if (offset != 0) throw new HttpError(409, "was interrupted");
                    needBegin = true;
                }
            }
            if (needBegin)
            {
                Upload created = Begin(session, path, size, q);
                bool finished = false;
                lock (gate)
                {
                    u = null;
                    if (session.Finished.Contains(id)) finished = true;
                    else if (!ended && !session.Active.TryGetValue(id, out u)) session.Active[id] = u = created;
                }
                if (u != created) Discard(created);
                if (finished) return "done";
                if (u == null) throw new HttpError(401, "Not connected"); // CableDrop is closing
            }
            lock (u)
            {
                if (u.Closed) throw new HttpError(409, "was interrupted");
                CurrentFile = u.Segments[u.Segments.Length - 1];
                LastActivity = DateTime.UtcNow;
                if (offset + body.Length == u.Received && body.Length > 0) return "ok"; // repeat of a saved piece
                if (offset != u.Received || offset + body.Length > u.Size) throw new HttpError(409, "changed while it was being sent");
                if (body.Length == 0 && u.Size > 0) throw new HttpError(400, "Empty piece");
                u.Stream.Position = offset; // a failed write may have left a partial piece
                u.Stream.Write(body, 0, body.Length);
                u.Hash.TransformBlock(body, 0, body.Length, null, 0);
                u.Received += body.Length;
                Interlocked.Add(ref BytesDone, body.Length);
                if (u.Received < u.Size) return "ok";

                u.Stream.Flush(true); // onto the disk itself, not just Windows' memory, before it is read back
                u.Stream.Dispose();
                u.Closed = true;
                u.Hash.TransformFinalBlock(new byte[0], 0, 0);
                var r = new ReceivedFile { Size = u.Size, Mtime = u.Mtime, Folder = u.Folder, ReceivedUtc = DateTime.UtcNow, Expected = u.Hash.Hash };
                u.Hash.Dispose();
                r.Path = Finish(u);
                r.Name = r.Path.Substring(u.Folder.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                lock (received) received.Add(r);
                toVerify.Add(r);
            }
            lock (gate)
            {
                session.Active.Remove(id);
                session.Finished.Add(id);
            }
            Interlocked.Increment(ref FilesDone);
            RemoveEmptyPartFolder(u);
            return "done";
        }
        catch (IOException e)
        {
            if ((e.HResult & 0xFFFF) == 112) throw new HttpError(507, "did not fit: the receiving PC is out of disk space");
            LastProblem = e.Message;
            throw new HttpError(500, "could not be saved on the receiving PC");
        }
        catch (UnauthorizedAccessException e)
        {
            LastProblem = e.Message;
            throw new HttpError(500, "could not be saved on the receiving PC");
        }
    }

    Upload Begin(Session session, string path, long size, Dictionary<string, string> q)
    {
        var segments = SafeSegments(path);
        string currentSaveTo = SaveTo;
        try
        {
            if (new DriveInfo(Path.GetPathRoot(currentSaveTo)).AvailableFreeSpace < size)
                throw new HttpError(507, "did not fit: the receiving PC is out of disk space");
        }
        catch (ArgumentException) { } // network folder: no drive to ask

        string folder;
        bool createdFolder = false;
        lock (gate)
        {
            if (session.Folder == null)
            {
                // Chosen and made in one step, so two PCs that start in the same second never share a folder and manifest.
                string name = Path.Combine(saveTo, "Transfer " + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture));
                string candidate = name;
                for (int i = 2; Directory.Exists(Long(candidate)); i++) candidate = name + " (" + i + ")";
                Directory.CreateDirectory(Long(candidate));
                session.Folder = candidate;
                createdFolder = true;
            }
            folder = session.Folder;
        }
        if (createdFolder) EnsureManifestHeader(folder);
        string parts = Path.Combine(folder, PartFolder);
        var u = new Upload { Folder = folder, Segments = segments, Size = size, Hash = new SHA256CryptoServiceProvider() };
        string m; long ms;
        if (q.TryGetValue("mtime", out m) && long.TryParse(m, out ms)) u.Mtime = ms;
        u.Part = Path.Combine(parts, Interlocked.Increment(ref partNumber) + ".part");
        for (int attempt = 1; ; attempt++)
        {
            Directory.CreateDirectory(Long(parts));
            try { u.Stream = new FileStream(Long(u.Part), FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096); return u; }
            catch (DirectoryNotFoundException) { if (attempt == 3) throw; } // another file just finished and took the empty folder with it
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    // The same mark browsers put on downloads, so Windows and Office warn before opening the file.
    static bool MarkAsForeign(string path)
    {
        using (var h = CreateFileW(Long(path) + ":Zone.Identifier", 0x40000000, 0, IntPtr.Zero, 2, 0, IntPtr.Zero))
        {
            if (h.IsInvalid) return false; // for example a FAT or network folder
            var text = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
            using (var f = new FileStream(h, FileAccess.Write)) f.Write(text, 0, text.Length);
            return true;
        }
    }

    // Returns where the file ended up.
    string Finish(Upload u)
    {
        if (!MarkAsForeign(u.Part)) MarkFailed = true;
        if (u.Mtime > 0)
            try { File.SetLastWriteTimeUtc(Long(u.Part), new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(u.Mtime)); }
            catch (ArgumentException) { }
        lock (gate)
        {
            string final = u.Segments.Aggregate(u.Folder, Path.Combine);
            string dir = Path.GetDirectoryName(final), stem = Path.GetFileNameWithoutExtension(final), ext = Path.GetExtension(final);
            Directory.CreateDirectory(Long(dir));
            for (int i = 2; File.Exists(Long(final)) || Directory.Exists(Long(final)); i++)
                final = Path.Combine(dir, stem + " (" + i + ")" + ext);
            File.Move(Long(u.Part), Long(final));
            return final;
        }
    }

    string Cancel(Session session, Dictionary<string, string> q)
    {
        string id; Upload u;
        if (!q.TryGetValue("id", out id)) throw new HttpError(400, "Bad request");
        lock (gate)
        {
            if (!session.Active.TryGetValue(id, out u)) return "ok";
            session.Active.Remove(id);
        }
        Discard(u);
        return "ok";
    }

    void Discard(Upload u)
    {
        lock (u)
        {
            try { u.Closed = true; u.Stream.Dispose(); } catch (IOException) { }
            u.Hash.Dispose();
            try { File.Delete(Long(u.Part)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        RemoveEmptyPartFolder(u);
    }

    void RemoveEmptyPartFolder(Upload u)
    {
        lock (gate)
        {
            if (sessions.Values.Any(s => s.Active.Values.Any(a => a.Folder == u.Folder))) return; // still in use
            try { Directory.Delete(Long(Path.GetDirectoryName(u.Part)), false); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public void DiscardUnfinished()
    {
        List<Upload> left;
        lock (gate)
        {
            left = sessions.Values.SelectMany(s => s.Active.Values).ToList();
            sessions.Clear();
            ended = true;
        }
        foreach (var u in left) Discard(u);
    }

    // ---- names

    static readonly Regex Reserved = new Regex("^(CON|PRN|AUX|NUL|CONIN\\$|CONOUT\\$|COM[0-9\u00B9\u00B2\u00B3]|LPT[0-9\u00B9\u00B2\u00B3])\\s*(\\.|$)", RegexOptions.IgnoreCase);

    // Invisible characters that can disguise a name, such as making "fdp.exe" read as "exe.pdf".
    static bool Hidden(char c)
    {
        return c < 32 || (c >= 0x7F && c <= 0x9F) || c == 0xAD || c == 0x61C || c == 0x200B || c == 0x200E || c == 0x200F ||
            (c >= 0x2028 && c <= 0x202E) || (c >= 0x2060 && c <= 0x206F) || c == 0xFEFF;
    }

    // Turns a path sent by the browser into names that can only land inside the save folder.
    static string[] SafeSegments(string path)
    {
        var result = new List<string>();
        foreach (var raw in path.Split('/', '\\'))
        {
            if (raw == "" || raw == ".") continue;
            var sb = new StringBuilder();
            foreach (char ch in raw) sb.Append(Hidden(ch) || "<>:\"|?*".IndexOf(ch) >= 0 ? '_' : ch);
            string name = sb.ToString().TrimEnd(' ', '.');
            if (name == "") name = "_";
            if (Reserved.IsMatch(name)) name = "_" + name;
            result.Add(name);
        }
        if (result.Count == 0) throw new HttpError(400, "has no name");
        return result.ToArray();
    }

    static string Long(string path)
    {
        if (path.StartsWith(@"\\?\")) return path;
        return path.StartsWith(@"\\") ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
    }

    static readonly uint[] Table = MakeTable();
    static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
    static uint Crc32(byte[] data)
    {
        uint r = 0xFFFFFFFF;
        for (int i = 0; i < data.Length; i++) r = Table[(r ^ data[i]) & 255] ^ (r >> 8);
        return r ^ 0xFFFFFFFF;
    }
}

class Wired
{
    public string Name;
    public IPAddress Address;
    public bool HasGateway;
    // With no router on the line Windows gives itself a 169.254 address. Office networks and VPNs do not look like that.
    public bool IsDirect { get { var b = Address.GetAddressBytes(); return !HasGateway && b[0] == 169 && b[1] == 254; } }
    public string Key { get { return ToString() + HasGateway; } }
    public override string ToString() { return Name + "  (" + Address + ")"; }

    static readonly Regex Virtual = new Regex("virtual|hyper-v|vmware|vpn|tap-|tunnel|wireguard|bluetooth|loopback|anyconnect|fortinet|globalprotect|pangp|zscaler", RegexOptions.IgnoreCase);

    // Physical wired adapters that are plugged in. Wi-Fi is never used.
    public static List<Wired> Find()
    {
        var found = new List<Wired>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up) continue;
            if (n.NetworkInterfaceType != NetworkInterfaceType.Ethernet && n.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet) continue;
            if (Virtual.IsMatch(n.Description) || Virtual.IsMatch(n.Name)) continue;
            IPInterfaceProperties props;
            try { props = n.GetIPProperties(); }
            catch (NetworkInformationException) { continue; } // it just went away
            foreach (var a in props.UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork)
                    found.Add(new Wired
                    {
                        Name = n.Name,
                        Address = a.Address,
                        HasGateway = props.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any))
                    });
        }
        return found;
    }
}

class MainForm : Form
{
    readonly Server server;
    readonly IPAddress fixedAddress; // only used for testing
    readonly int[] ports;
    readonly ComboBox adapters = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 440, AccessibleName = "Ethernet port" };
    readonly TextBox address = Big(), code = Big();
    readonly Label hint = Body(""), folder = Body(""), status = Body("");
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
    readonly Button approve = new Button { Text = "Use this network anyway", AutoSize = true, Visible = false, Margin = new Padding(3, 0, 3, 14) };
    readonly ListView received = new ListView { View = View.Details, FullRowSelect = true, ShowItemToolTips = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, Width = 440, Height = 150, Margin = new Padding(3, 0, 3, 14), AccessibleName = "Received files" };
    string listeningOn = "", adapterKey, approvedKey;
    long lastBytes;

    static TextBox Big()
    {
        return new TextBox { ReadOnly = true, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 20f, FontStyle.Bold), Width = 440, BackColor = Color.White, ForeColor = Color.FromArgb(11, 100, 113), TabStop = false };
    }
    static Label Body(string s) { return new Label { Text = s, AutoSize = true, MaximumSize = new Size(440, 0), Margin = new Padding(3, 0, 3, 14) }; }
    static Label Head(string s) { return new Label { Text = s, AutoSize = true, MaximumSize = new Size(440, 0), Font = new Font("Segoe UI", 9.75f, FontStyle.Bold), Margin = new Padding(3, 4, 3, 2) }; }

    public MainForm(Server server, IPAddress fixedAddress, int[] ports)
    {
        this.server = server;
        this.fixedAddress = fixedAddress;
        this.ports = ports;
        Text = "CableDrop";
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.ico")) Icon = new Icon(s);
        Font = new Font("Segoe UI", 9.75f);
        BackColor = Color.White;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(490, 660);

        var change = new Button { Text = "Change folder", AutoSize = true };
        var open = new Button { Text = "Open folder", AutoSize = true };
        change.Click += delegate
        {
            string chosen;
            try { chosen = FolderPicker.Show(Handle, "Save received files in", server.SaveTo); }
            catch (Exception e) { MessageBox.Show(this, e.Message, "CableDrop"); return; }
            if (chosen != null) { server.SaveTo = chosen; folder.Text = server.SaveTo; }
        };
        open.Click += delegate
        {
            try { Directory.CreateDirectory(server.SaveTo); Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + server.SaveTo + "\""); }
            catch (Exception e) { MessageBox.Show(this, e.Message, "CableDrop"); }
        };
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 0, 0, 14) };
        buttons.Controls.Add(change);
        buttons.Controls.Add(open);

        var stack = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(18, 14, 18, 14) };
        stack.Controls.AddRange(new Control[] {
            Head("Ethernet port"), adapters, hint, approve,
            Head("1. On the other PC, open a web browser and go to"), address,
            Head("2. Enter this code there"), code,
            Head("Files are saved in"), folder, buttons,
            Head("Status"), status,
            Head("Received files"), received });
        Controls.Add(stack);
        received.Columns.Add("Name");
        received.Columns.Add("Size", -2, HorizontalAlignment.Right);
        received.Columns.Add("Verified");

        approve.Click += delegate
        {
            var w = adapters.SelectedItem as Wired;
            if (w != null) approvedKey = w.Key;
            Listen();
        };
        folder.Text = server.SaveTo;
        timer.Tick += delegate { Tick(); };
        adapters.SelectedIndexChanged += delegate { Listen(); };
        Load += delegate
        {
            // Sized here, after Windows has scaled the window for the screen.
            int w = received.ClientSize.Width - SystemInformation.VerticalScrollBarWidth, side = w / 5;
            received.Columns[0].Width = w - 2 * side;
            received.Columns[1].Width = side;
            received.Columns[2].Width = side;
            Tick();
            timer.Start();
        };
        FormClosing += (s, e) =>
        {
            if (server.ActiveCount > 0 && e.CloseReason == CloseReason.UserClosing &&
                MessageBox.Show(this, "A file is still being received. Close anyway?", "CableDrop", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            { e.Cancel = true; return; }
            timer.Stop();
            server.Stop();
            server.DiscardUnfinished();
            server.FinishManifests();
        };
    }

    void Tick()
    {
        List<Wired> list;
        try
        {
            list = fixedAddress != null
                ? new List<Wired> { new Wired { Name = "Test", Address = fixedAddress } }
                : Wired.Find();
        }
        catch (NetworkInformationException) { return; } // an adapter went away while being read; the next look is in a second
        string key = string.Join("|", list.Select(w => w.Key));
        if (key != adapterKey)
        {
            string selected = adapters.SelectedItem == null ? "" : adapters.SelectedItem.ToString();
            adapterKey = key;
            if (!list.Any(w => w.Key == approvedKey)) approvedKey = null; // unplugging withdraws approval
            adapters.Items.Clear();
            adapters.Items.AddRange(list.ToArray());
            adapters.Enabled = list.Count > 1;
            int i = list.FindIndex(w => w.ToString() == selected);
            if (i < 0) i = list.FindIndex(w => w.IsDirect);
            if (list.Count > 0) adapters.SelectedIndex = Math.Max(i, 0);
        }
        Listen();

        code.Text = server.Code.Substring(0, 3) + " " + server.Code.Substring(3);
        long bytes = Interlocked.Read(ref server.BytesDone), files = Interlocked.Read(ref server.FilesDone);
        bool receiving = (DateTime.UtcNow - server.LastActivity).TotalSeconds < 5;
        string total = files.ToString("N0") + (files == 1 ? " file, " : " files, ") + Readable(bytes);
        if (receiving)
        {
            status.Text = "Receiving " + server.CurrentFile + "\r\n" + total + " so far, " + Readable(Math.Max(0, bytes - lastBytes)) + "/s";
            SetThreadExecutionState(1); // keep this PC awake while files arrive
        }
        else if (server.ActiveCount > 0) status.Text = "Waiting for the other PC. Check the cable.\r\n" + total + " so far";
        else if (files > 0) status.Text = "Received " + total + ".\r\nThe other PC's page says when everything is finished.";
        else status.Text = server.Connected ? "Connected. Choose files on the other PC." : "Waiting for the other PC to connect.";
        int failed = ShowReceived();
        if (failed > 0) status.Text += "\r\n" + failed + (failed == 1 ? " file" : " files") + " failed the check. Send " + (failed == 1 ? "it" : "them") + " again.";
        if (server.MarkFailed) status.Text += "\r\nThis save folder can't store Windows' safety mark, so scan these files before opening them.";
        int waiting = server.RowsWaiting;
        if (waiting > 0 && server.RowsWaitingWhy != "") status.Text += "\r\n" + waiting + (waiting == 1 ? " file is" : " files are") + " not in CableDrop-Manifest.csv yet. " + server.RowsWaitingWhy;
        if (server.LastProblem != "") status.Text += "\r\nLast problem: " + server.LastProblem;
        lastBytes = bytes;
    }

    // Adds new files to the list and updates checks that finished; returns how many failed.
    int ShowReceived()
    {
        var all = server.Received();
        for (int i = 0; i < all.Length; i++)
        {
            var r = all[i];
            if (i >= received.Items.Count)
            {
                var added = received.Items.Add(new ListViewItem(new[] { r.Name, Readable(r.Size), "" }) { UseItemStyleForSubItems = false });
                added.EnsureVisible();
            }
            var item = received.Items[i];
            if (item.SubItems[2].Text == r.Verdict) continue;
            item.SubItems[2].Text = r.Verdict;
            item.SubItems[2].ForeColor = r.Verdict == "Verified" ? Color.FromArgb(16, 124, 16) : r.Verdict == "Failed" ? Color.FromArgb(196, 43, 28) : SystemColors.GrayText;
            item.ToolTipText = r.Name + "\r\n" + r.Detail;
        }
        return all.Count(r => r.Verdict == "Failed");
    }

    void Listen()
    {
        var w = adapters.SelectedItem as Wired;
        bool allowed = w != null && (w.IsDirect || fixedAddress != null || w.Key == approvedKey);
        if (!allowed && listeningOn != "") { server.Stop(); listeningOn = ""; }
        approve.Visible = w != null && !allowed;
        if (w != null && !allowed)
        {
            address.Text = "Off";
            hint.Text = "This does not look like a direct cable. On a shared network, others could see the sign-in page and read files as they are sent. Continue only if you set this address yourself for a direct cable, or trust everyone on the network.";
            return;
        }
        if (w == null)
        {
            address.Text = "Waiting for cable";
            hint.Text = "Connect the Ethernet cable to both PCs. An address can take up to a minute to appear.";
            return;
        }
        if (listeningOn == w.Address.ToString()) return;
        try
        {
            server.Start(w.Address, ports);
            listeningOn = w.Address.ToString();
            address.Text = "http://" + listeningOn + (server.Port == 80 ? "" : ":" + server.Port);
            hint.Text = !w.IsDirect && fixedAddress == null
                ? "On, because you allowed this network. Transfers are not encrypted. Close CableDrop when you are done."
                : "If Windows asks about network access, choose Allow.";
        }
        catch (SocketException e)
        {
            listeningOn = "";
            address.Text = "Not ready yet";
            hint.Text = "Trying again: " + e.Message;
        }
    }

    static string Readable(long b)
    {
        string[] u = { "bytes", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < 4) { v /= 1024; i++; }
        return v.ToString(i == 0 ? "0" : "0.0") + " " + u[i];
    }

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main(string[] args)
    {
        // Options for testing: --ip 127.0.0.1 --port 8099 --dir C:\somewhere --code 123456
        var o = new Dictionary<string, string>();
        for (int i = 0; i + 1 < args.Length; i += 2) o[args[i]] = args[i + 1];
        string dir = o.ContainsKey("--dir") ? o["--dir"]
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "CableDrop");

        SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var server = new Server(Path.GetFullPath(dir), o.ContainsKey("--code") ? o["--code"] : null);
        Application.Run(new MainForm(server,
            o.ContainsKey("--ip") ? IPAddress.Parse(o["--ip"]) : null,
            o.ContainsKey("--port") ? new[] { int.Parse(o["--port"]) } : new[] { 80, 8080, 8090 }));
    }
}
