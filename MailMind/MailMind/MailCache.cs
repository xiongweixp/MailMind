using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace MailMind;

// Cached UIDs are scoped by account, folder and UIDVALIDITY.
public sealed class MailCache
{
    private readonly string connectionString;
    public MailCache()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailMind");
        Directory.CreateDirectory(dir);
        connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir, "mailmind.db") }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = @"PRAGMA journal_mode=WAL;
CREATE TABLE IF NOT EXISTS folders (account TEXT NOT NULL, path TEXT NOT NULL, name TEXT NOT NULL, depth INTEGER NOT NULL, selectable INTEGER NOT NULL, validity INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(account,path));
CREATE TABLE IF NOT EXISTS messages (account TEXT NOT NULL, folder TEXT NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL, sender TEXT NOT NULL, subject TEXT NOT NULL, date TEXT NOT NULL, preview TEXT NOT NULL, body TEXT, PRIMARY KEY(account,folder,validity,uid));
CREATE TABLE IF NOT EXISTS classifications (account TEXT NOT NULL, folder TEXT NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL, fingerprint TEXT NOT NULL, label TEXT NOT NULL, PRIMARY KEY(account,folder,validity,uid,fingerprint));";
        cmd.ExecuteNonQuery();
        cmd.CommandText = @"CREATE TABLE IF NOT EXISTS attachment_sets (account TEXT NOT NULL, folder TEXT NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL, PRIMARY KEY(account,folder,validity,uid));
CREATE TABLE IF NOT EXISTS attachments (account TEXT NOT NULL, folder TEXT NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL, position INTEGER NOT NULL, name TEXT NOT NULL, content_type TEXT NOT NULL, data BLOB NOT NULL, PRIMARY KEY(account,folder,validity,uid,position));";
        cmd.ExecuteNonQuery();
        using var migration = db.CreateCommand();
        migration.CommandText = "PRAGMA table_info(messages)";
        using var columns = migration.ExecuteReader();
        bool hasHtml = false, hasSeen = false, hasHtmlVersion = false, hasRecipients = false, hasCc = false;
        while (columns.Read()) { if (columns.GetString(1) == "html_body") hasHtml = true; if (columns.GetString(1) == "is_seen") hasSeen = true; if (columns.GetString(1) == "html_version") hasHtmlVersion = true; if (columns.GetString(1) == "recipients") hasRecipients = true; if (columns.GetString(1) == "cc") hasCc = true; }
        columns.Close();
        if (!hasHtml) { migration.CommandText = "ALTER TABLE messages ADD COLUMN html_body TEXT"; migration.ExecuteNonQuery(); }
        if (!hasSeen) { migration.CommandText = "ALTER TABLE messages ADD COLUMN is_seen INTEGER"; migration.ExecuteNonQuery(); }
        if (!hasHtmlVersion) { migration.CommandText = "ALTER TABLE messages ADD COLUMN html_version INTEGER NOT NULL DEFAULT 0"; migration.ExecuteNonQuery(); }
        if (!hasRecipients) { migration.CommandText = "ALTER TABLE messages ADD COLUMN recipients TEXT"; migration.ExecuteNonQuery(); }
        if (!hasCc) { migration.CommandText = "ALTER TABLE messages ADD COLUMN cc TEXT"; migration.ExecuteNonQuery(); }
        migration.CommandText = "CREATE TABLE IF NOT EXISTS attachment_flags (account TEXT NOT NULL, folder TEXT NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL, has_attachments INTEGER NOT NULL, PRIMARY KEY(account,folder,validity,uid))"; migration.ExecuteNonQuery();
        migration.CommandText = "INSERT OR IGNORE INTO attachment_flags SELECT s.account,s.folder,s.validity,s.uid,EXISTS(SELECT 1 FROM attachments a WHERE a.account=s.account AND a.folder=s.folder AND a.validity=s.validity AND a.uid=s.uid) FROM attachment_sets s"; migration.ExecuteNonQuery();
        migration.CommandText = @"CREATE TABLE IF NOT EXISTS embedding_index (account TEXT NOT NULL, folder TEXT NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL, fingerprint TEXT NOT NULL, configuration TEXT NOT NULL, complete_body INTEGER NOT NULL, PRIMARY KEY(account,folder,validity,uid));
CREATE TABLE IF NOT EXISTS embedding_chunks (account TEXT NOT NULL, folder TEXT NOT NULL, validity INTEGER NOT NULL, uid INTEGER NOT NULL, chunk INTEGER NOT NULL, vector BLOB NOT NULL, PRIMARY KEY(account,folder,validity,uid,chunk));
DELETE FROM embedding_index WHERE NOT EXISTS (SELECT 1 FROM messages m JOIN folders f ON f.account=m.account AND f.path=m.folder AND f.validity=m.validity WHERE m.account=embedding_index.account AND m.folder=embedding_index.folder AND m.validity=embedding_index.validity AND m.uid=embedding_index.uid);
DELETE FROM embedding_chunks WHERE NOT EXISTS (SELECT 1 FROM embedding_index i WHERE i.account=embedding_chunks.account AND i.folder=embedding_chunks.folder AND i.validity=embedding_chunks.validity AND i.uid=embedding_chunks.uid);"; migration.ExecuteNonQuery();
    }
    private SqliteConnection Open() { var db = new SqliteConnection(connectionString); db.Open(); return db; }
    public (string? Body, string? Html)? CachedIndexContent(MailItem item)
    {
        using var db = Open(); using var c = db.CreateCommand(); Key(c, item.Account, item.Folder, item.Validity, item.Uid);
        c.CommandText = "SELECT body,html_body FROM messages WHERE account=$a AND folder=$f AND validity=$v AND uid=$u";
        using var r = c.ExecuteReader();
        return r.Read() ? (r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)) : null;
    }
    public List<float[]>? IndexVectors(MailItem item, string fingerprint, string configuration)
    {
        using var db = Open(); using var c = db.CreateCommand(); Key(c, item.Account, item.Folder, item.Validity, item.Uid);
        c.Parameters.AddWithValue("$hash", fingerprint); c.Parameters.AddWithValue("$config", configuration);
        c.CommandText = "SELECT vector FROM embedding_chunks WHERE account=$a AND folder=$f AND validity=$v AND uid=$u AND EXISTS (SELECT 1 FROM embedding_index i WHERE i.account=$a AND i.folder=$f AND i.validity=$v AND i.uid=$u AND i.fingerprint=$hash AND i.configuration=$config) ORDER BY chunk";
        using var r = c.ExecuteReader(); var result = new List<float[]>();
        while (r.Read()) { var bytes = (byte[])r[0]; if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0) return null; var vector = new float[bytes.Length / sizeof(float)]; Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length); result.Add(vector); }
        return result.Count == 0 ? null : result;
    }
    public bool PutIndexVectors(MailItem item, string? body, string? html, string fingerprint, string configuration, IReadOnlyList<float[]> vectors)
    {
        using var db = Open(); using var tx = db.BeginTransaction(); using var c = db.CreateCommand(); c.Transaction = tx; Key(c, item.Account, item.Folder, item.Validity, item.Uid);
        c.Parameters.AddWithValue("$sender", item.Sender); c.Parameters.AddWithValue("$subject", item.Subject); c.Parameters.AddWithValue("$preview", item.Preview); c.Parameters.AddWithValue("$body", (object?)body ?? DBNull.Value); c.Parameters.AddWithValue("$html", (object?)html ?? DBNull.Value);
        c.CommandText = "SELECT 1 FROM messages m JOIN folders f ON f.account=m.account AND f.path=m.folder AND f.validity=m.validity WHERE m.account=$a AND m.folder=$f AND m.validity=$v AND m.uid=$u AND m.sender=$sender AND m.subject=$subject AND m.preview=$preview AND m.body IS $body AND m.html_body IS $html";
        if (c.ExecuteScalar() == null) return false;
        c.CommandText = "DELETE FROM embedding_chunks WHERE account=$a AND folder=$f AND validity=$v AND uid=$u; DELETE FROM embedding_index WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; c.ExecuteNonQuery();
        c.Parameters.AddWithValue("$hash", fingerprint); c.Parameters.AddWithValue("$config", configuration); c.Parameters.AddWithValue("$complete", body != null || html != null ? 1 : 0);
        c.CommandText = "INSERT INTO embedding_index VALUES($a,$f,$v,$u,$hash,$config,$complete)"; c.ExecuteNonQuery();
        c.CommandText = "INSERT INTO embedding_chunks VALUES($a,$f,$v,$u,$chunk,$vector)"; var chunk = c.Parameters.Add("$chunk", SqliteType.Integer); var vectorParameter = c.Parameters.Add("$vector", SqliteType.Blob);
        for (int i = 0; i < vectors.Count; i++) { var bytes = new byte[vectors[i].Length * sizeof(float)]; Buffer.BlockCopy(vectors[i], 0, bytes, 0, bytes.Length); chunk.Value = i; vectorParameter.Value = bytes; c.ExecuteNonQuery(); }
        tx.Commit(); return true;
    }
    public void RemoveAccount(string account)
    {
        using var db = Open(); using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM folders WHERE account=$a COLLATE NOCASE; DELETE FROM messages WHERE account=$a COLLATE NOCASE; DELETE FROM classifications WHERE account=$a COLLATE NOCASE; DELETE FROM attachments WHERE account=$a COLLATE NOCASE; DELETE FROM attachment_sets WHERE account=$a COLLATE NOCASE; DELETE FROM attachment_flags WHERE account=$a COLLATE NOCASE; DELETE FROM embedding_index WHERE account=$a COLLATE NOCASE; DELETE FROM embedding_chunks WHERE account=$a COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$a", account); cmd.ExecuteNonQuery(); tx.Commit();
    }
    public string? Classification(MailItem item, string fingerprint) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT label FROM classifications WHERE account=$a AND folder=$f AND validity=$v AND uid=$u AND fingerprint=$fingerprint"; Key(c,item.Account,item.Folder,item.Validity,item.Uid); c.Parameters.AddWithValue("$fingerprint",fingerprint); return c.ExecuteScalar() as string; }
    public void PutClassification(MailItem item, string fingerprint, string label) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="INSERT OR REPLACE INTO classifications(account,folder,validity,uid,fingerprint,label) VALUES($a,$f,$v,$u,$fingerprint,$label)"; Key(c,item.Account,item.Folder,item.Validity,item.Uid); c.Parameters.AddWithValue("$fingerprint",fingerprint); c.Parameters.AddWithValue("$label",label); c.ExecuteNonQuery(); }
    public void SaveFolders(string account, IReadOnlyList<MailFolderInfo> folders)
    {
        using var db = Open(); using var tx = db.BeginTransaction();
        using var paths = db.CreateCommand(); paths.Transaction = tx; paths.CommandText = "CREATE TEMP TABLE IF NOT EXISTS sync_folders (path TEXT PRIMARY KEY); DELETE FROM sync_folders"; paths.ExecuteNonQuery();
        paths.CommandText = "INSERT INTO sync_folders VALUES ($p)"; var pathParameter = paths.Parameters.Add("$p", SqliteType.Text);
        foreach (var folder in folders) { pathParameter.Value = folder.Path; paths.ExecuteNonQuery(); }
        using var del = db.CreateCommand(); del.Transaction = tx; del.CommandText = "DELETE FROM folders WHERE account=$a AND path NOT IN (SELECT path FROM sync_folders)"; del.Parameters.AddWithValue("$a", account); del.ExecuteNonQuery();
        foreach (var folder in folders) { using var c = db.CreateCommand(); c.Transaction = tx; c.CommandText = "INSERT INTO folders(account,path,name,depth,selectable,validity) VALUES($a,$p,$n,$d,$s,0) ON CONFLICT(account,path) DO UPDATE SET name=$n,depth=$d,selectable=$s"; c.Parameters.AddWithValue("$a",account); c.Parameters.AddWithValue("$p",folder.Path); c.Parameters.AddWithValue("$n",folder.Name); c.Parameters.AddWithValue("$d",folder.Depth); c.Parameters.AddWithValue("$s",folder.Selectable ? 1 : 0); c.ExecuteNonQuery(); }
        tx.Commit();
    }
    public List<MailFolderInfo> Folders(string account)
    {
        using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT path,name,depth,selectable FROM folders WHERE account=$a ORDER BY path COLLATE NOCASE"; c.Parameters.AddWithValue("$a",account); using var r=c.ExecuteReader(); var result=new List<MailFolderInfo>(); while(r.Read()) result.Add(new(r.GetString(0),r.GetString(1),r.GetInt32(2),r.GetInt32(3)!=0)); return result;
    }
    public List<MailItem> SearchAgentMessages(string account, string? folder, string query, string sender, string from, string to, int offset, int limit)
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = @"SELECT m.folder,m.validity,m.uid,m.sender,m.subject,m.date,m.preview,m.is_seen
FROM messages m JOIN folders f ON f.account=m.account AND f.path=m.folder AND f.validity=m.validity
WHERE m.account=$account AND ($folder='' OR m.folder=$folder)
AND ($folder<>'' OR lower(trim(f.name)) NOT IN ('已删除','已刪除','trash','deleted items','deleted messages'))
AND ($query='' OR instr(lower(m.sender),lower($query))>0 OR instr(lower(m.subject),lower($query))>0 OR instr(lower(m.preview),lower($query))>0)
AND ($sender='' OR instr(lower(m.sender),lower($sender))>0)
AND ($from='' OR substr(m.date,1,10)>=$from) AND ($to='' OR substr(m.date,1,10)<=$to)
ORDER BY m.date DESC,m.folder,m.uid DESC LIMIT $limit OFFSET $offset";
        cmd.Parameters.AddWithValue("$account", account); cmd.Parameters.AddWithValue("$folder", folder ?? "");
        cmd.Parameters.AddWithValue("$query", query); cmd.Parameters.AddWithValue("$sender", sender);
        cmd.Parameters.AddWithValue("$from", from); cmd.Parameters.AddWithValue("$to", to);
        cmd.Parameters.AddWithValue("$offset", offset); cmd.Parameters.AddWithValue("$limit", limit);
        using var rows = cmd.ExecuteReader(); var result = new List<MailItem>();
        while (rows.Read()) result.Add(new MailItem((uint)rows.GetInt64(2), rows.GetString(3), rows.GetString(4), rows.GetString(5), rows.GetString(6), rows.IsDBNull(7) ? null : rows.GetInt32(7) != 0) { Account = account, Folder = rows.GetString(0), Validity = (uint)rows.GetInt64(1) });
        return result;
    }
    public void SetValidity(string account,string folder,uint validity)
    {
        using var db=Open(); using var tx=db.BeginTransaction(); using var c=db.CreateCommand(); c.Transaction=tx; c.CommandText="DELETE FROM messages WHERE account=$a AND folder=$f AND validity<>$v; DELETE FROM attachments WHERE account=$a AND folder=$f AND validity<>$v; DELETE FROM attachment_sets WHERE account=$a AND folder=$f AND validity<>$v; DELETE FROM attachment_flags WHERE account=$a AND folder=$f AND validity<>$v; DELETE FROM embedding_index WHERE account=$a AND folder=$f AND validity<>$v; DELETE FROM embedding_chunks WHERE account=$a AND folder=$f AND validity<>$v; UPDATE folders SET validity=$v WHERE account=$a AND path=$f"; c.Parameters.AddWithValue("$a",account); c.Parameters.AddWithValue("$f",folder); c.Parameters.AddWithValue("$v",validity); c.ExecuteNonQuery(); tx.Commit();
    }
    public uint Validity(string account,string folder) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT validity FROM folders WHERE account=$a AND path=$f"; c.Parameters.AddWithValue("$a",account); c.Parameters.AddWithValue("$f",folder); return Convert.ToUInt32(c.ExecuteScalar() ?? 0); }
    public void RemoveMissing(string account, string folder, uint validity, IReadOnlyCollection<uint> uids)
    {
        using var db = Open(); using var tx = db.BeginTransaction();
        using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = "CREATE TEMP TABLE IF NOT EXISTS sync_uids (uid INTEGER PRIMARY KEY); DELETE FROM sync_uids"; c.ExecuteNonQuery();
        c.CommandText = "INSERT INTO sync_uids VALUES ($uid)"; var parameter = c.Parameters.Add("$uid", SqliteType.Integer);
        foreach (var uid in uids) { parameter.Value = uid; c.ExecuteNonQuery(); }
        c.Parameters.Clear(); c.Parameters.AddWithValue("$a", account); c.Parameters.AddWithValue("$f", folder); c.Parameters.AddWithValue("$v", validity);
        foreach (var table in new[] { "messages", "attachments", "attachment_sets", "attachment_flags", "classifications", "embedding_index", "embedding_chunks" })
        {
            c.CommandText = $"DELETE FROM {table} WHERE account=$a AND folder=$f AND (validity<>$v OR uid NOT IN (SELECT uid FROM sync_uids))";
            c.ExecuteNonQuery();
        }
        c.CommandText = "UPDATE folders SET validity=$v WHERE account=$a AND path=$f"; c.ExecuteNonQuery();
        tx.Commit();
    }
    public List<uint> Uids(string account,string folder,uint validity) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT uid FROM messages WHERE account=$a AND folder=$f AND validity=$v ORDER BY uid DESC"; c.Parameters.AddWithValue("$a",account); c.Parameters.AddWithValue("$f",folder); c.Parameters.AddWithValue("$v",validity); using var r=c.ExecuteReader(); var list=new List<uint>(); while(r.Read()) list.Add((uint)r.GetInt64(0)); return list; }
    public HashSet<uint> CompleteUids(string account, string folder, uint validity)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = @"SELECT m.uid FROM messages m JOIN attachment_sets s ON s.account=m.account AND s.folder=m.folder AND s.validity=m.validity AND s.uid=m.uid
WHERE m.account=$a AND m.folder=$f AND m.validity=$v AND (m.html_version>=2 OR m.body IS NOT NULL)";
        c.Parameters.AddWithValue("$a", account); c.Parameters.AddWithValue("$f", folder); c.Parameters.AddWithValue("$v", validity);
        using var r = c.ExecuteReader(); var result = new HashSet<uint>();
        while (r.Read()) result.Add((uint)r.GetInt64(0));
        return result;
    }
    public void UpdateSeen(string account, string folder, uint validity, IEnumerable<(uint Uid, bool Seen)> flags)
    {
        using var db = Open(); using var tx = db.BeginTransaction(); using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = "UPDATE messages SET is_seen=$seen WHERE account=$a AND folder=$f AND validity=$v AND uid=$u AND is_seen IS NOT $seen";
        c.Parameters.AddWithValue("$a", account); c.Parameters.AddWithValue("$f", folder); c.Parameters.AddWithValue("$v", validity);
        var uid = c.Parameters.Add("$u", SqliteType.Integer); var seen = c.Parameters.Add("$seen", SqliteType.Integer);
        foreach (var flag in flags) { uid.Value = flag.Uid; seen.Value = flag.Seen ? 1 : 0; c.ExecuteNonQuery(); }
        tx.Commit();
    }
    public MailItem? Get(string account,string folder,uint validity,uint uid) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT sender,subject,date,preview,is_seen,(SELECT has_attachments FROM attachment_flags f WHERE f.account=messages.account AND f.folder=messages.folder AND f.validity=messages.validity AND f.uid=messages.uid) FROM messages WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,account,folder,validity,uid); using var r=c.ExecuteReader(); return r.Read()?new MailItem(uid,r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.IsDBNull(4) ? null : r.GetInt32(4) != 0) { HasAttachments = r.IsDBNull(5) ? null : r.GetInt32(5) != 0 }:null; }
    public void PutAttachmentFlag(MailItem item) { if (!item.HasAttachments.HasValue) return; using var db=Open(); using var c=db.CreateCommand(); Key(c,item.Account,item.Folder,item.Validity,item.Uid); c.CommandText="INSERT OR REPLACE INTO attachment_flags VALUES($a,$f,$v,$u,$h)"; c.Parameters.AddWithValue("$h",item.HasAttachments.Value ? 1 : 0); c.ExecuteNonQuery(); }
    public void Put(string account,string folder,uint validity,MailItem item) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="INSERT INTO messages(account,folder,validity,uid,sender,subject,date,preview,is_seen) VALUES($a,$f,$v,$u,$s,$t,$d,$p,$seen) ON CONFLICT(account,folder,validity,uid) DO UPDATE SET sender=$s,subject=$t,date=$d,preview=$p,is_seen=$seen"; Key(c,account,folder,validity,item.Uid); c.Parameters.AddWithValue("$s",item.Sender); c.Parameters.AddWithValue("$t",item.Subject); c.Parameters.AddWithValue("$d",item.Date); c.Parameters.AddWithValue("$p",item.Preview); c.Parameters.AddWithValue("$seen",item.IsSeen.HasValue ? (object)(item.IsSeen.Value ? 1 : 0) : DBNull.Value); c.ExecuteNonQuery(); }
    public string? Body(string account,string folder,uint validity,uint uid) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT body FROM messages WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,account,folder,validity,uid); var value=c.ExecuteScalar(); return value is string body ? body : null; }
    public (string To, string Cc)? Recipients(MailItem item)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT recipients,cc FROM messages WHERE account=$a AND folder=$f AND validity=$v AND uid=$u";
        Key(c, item.Account, item.Folder, item.Validity, item.Uid);
        using var r = c.ExecuteReader();
        return r.Read() && !r.IsDBNull(0) && !r.IsDBNull(1) ? (r.GetString(0), r.GetString(1)) : null;
    }
    public void PutRecipients(MailItem item, string to, string cc)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "UPDATE messages SET recipients=$to,cc=$cc WHERE account=$a AND folder=$f AND validity=$v AND uid=$u";
        Key(c, item.Account, item.Folder, item.Validity, item.Uid);
        c.Parameters.AddWithValue("$to", to); c.Parameters.AddWithValue("$cc", cc); c.ExecuteNonQuery();
    }
    public void PutBody(string account,string folder,uint validity,uint uid,string body) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="UPDATE messages SET body=$b WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,account,folder,validity,uid); c.Parameters.AddWithValue("$b",body); c.ExecuteNonQuery(); }
    public string? HtmlBody(string account,string folder,uint validity,uint uid) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT html_body FROM messages WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,account,folder,validity,uid); return c.ExecuteScalar() as string; }
    public int HtmlVersion(string account,string folder,uint validity,uint uid) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="SELECT html_version FROM messages WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,account,folder,validity,uid); return Convert.ToInt32(c.ExecuteScalar() ?? 0); }
    public void PutHtmlBody(string account,string folder,uint validity,uint uid,string html) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="UPDATE messages SET html_body=$b,html_version=2 WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,account,folder,validity,uid); c.Parameters.AddWithValue("$b",html); c.ExecuteNonQuery(); }
    public void MarkSeen(string account,string folder,uint validity,uint uid) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="UPDATE messages SET is_seen=1 WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,account,folder,validity,uid); c.ExecuteNonQuery(); }
    public void SetSeen(MailItem item, bool seen) { using var db=Open(); using var c=db.CreateCommand(); c.CommandText="UPDATE messages SET is_seen=$seen WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,item.Account,item.Folder,item.Validity,item.Uid); c.Parameters.AddWithValue("$seen",seen ? 1 : 0); c.ExecuteNonQuery(); }
    public void Remove(MailItem item)
    {
        using var db=Open(); using var c=db.CreateCommand(); Key(c,item.Account,item.Folder,item.Validity,item.Uid);
        c.CommandText="DELETE FROM messages WHERE account=$a AND folder=$f AND validity=$v AND uid=$u; DELETE FROM classifications WHERE account=$a AND folder=$f AND validity=$v AND uid=$u; DELETE FROM attachments WHERE account=$a AND folder=$f AND validity=$v AND uid=$u; DELETE FROM attachment_sets WHERE account=$a AND folder=$f AND validity=$v AND uid=$u; DELETE FROM attachment_flags WHERE account=$a AND folder=$f AND validity=$v AND uid=$u; DELETE FROM embedding_index WHERE account=$a AND folder=$f AND validity=$v AND uid=$u; DELETE FROM embedding_chunks WHERE account=$a AND folder=$f AND validity=$v AND uid=$u";
        c.ExecuteNonQuery();
    }
    public List<MailAttachment>? Attachments(MailItem item)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT 1 FROM attachment_sets WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,item.Account,item.Folder,item.Validity,item.Uid);
        if (c.ExecuteScalar() == null) return null;
        c.CommandText = "SELECT name,content_type,data FROM attachments WHERE account=$a AND folder=$f AND validity=$v AND uid=$u ORDER BY position";
        using var r = c.ExecuteReader(); var result = new List<MailAttachment>();
        while (r.Read()) result.Add(new(r.GetString(0), r.GetString(1), (byte[])r[2]));
        return result;
    }
    public bool HasAttachmentSet(MailItem item)
    {
        using var db = Open(); using var c = db.CreateCommand();
        c.CommandText = "SELECT 1 FROM attachment_sets WHERE account=$a AND folder=$f AND validity=$v AND uid=$u";
        Key(c, item.Account, item.Folder, item.Validity, item.Uid);
        return c.ExecuteScalar() != null;
    }
    public void PutAttachments(MailItem item, IReadOnlyList<MailAttachment> attachments)
    {
        using var db = Open(); using var tx = db.BeginTransaction(); using var c = db.CreateCommand(); c.Transaction = tx;
        c.CommandText = "DELETE FROM attachments WHERE account=$a AND folder=$f AND validity=$v AND uid=$u"; Key(c,item.Account,item.Folder,item.Validity,item.Uid); c.ExecuteNonQuery();
        for (int i = 0; i < attachments.Count; i++)
        {
            using var row = db.CreateCommand(); row.Transaction = tx; Key(row,item.Account,item.Folder,item.Validity,item.Uid);
            row.CommandText = "INSERT INTO attachments VALUES($a,$f,$v,$u,$i,$n,$t,$d)";
            row.Parameters.AddWithValue("$i",i); row.Parameters.AddWithValue("$n",attachments[i].Name); row.Parameters.AddWithValue("$t",attachments[i].ContentType); row.Parameters.AddWithValue("$d",attachments[i].Data); row.ExecuteNonQuery();
        }
        c.CommandText = "INSERT OR REPLACE INTO attachment_sets VALUES($a,$f,$v,$u)"; c.ExecuteNonQuery(); tx.Commit();
    }
    private static void Key(SqliteCommand c,string a,string f,uint v,uint u) { c.Parameters.AddWithValue("$a",a); c.Parameters.AddWithValue("$f",f); c.Parameters.AddWithValue("$v",v); c.Parameters.AddWithValue("$u",u); }
}
