using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Hyperion.Services.Memory;

/// <summary>
/// Derived, rebuildable vector cache kept in a sidecar SQLite file (Memory:Embedding:CachePath, default
/// memory-embeddings.db) so chat.db is not bloated and no EF migration is needed. Entries are keyed by
/// (memoryId, model) and invalidated when LongTermMemory.UpdatedAt changes. Hot vectors are held in memory.
/// </summary>
public sealed class EmbeddingCache
{
    private readonly string _connStr;
    private readonly ConcurrentDictionary<(int Id, string Model), (long Stamp, float[] Vec)> _mem = new();
    private readonly ConcurrentDictionary<(int Id, string Model), (long Stamp, float[] Vec)> _skillMem = new();
    private int _loaded; // 0 = not yet loaded from disk

    public EmbeddingCache(IConfiguration config)
    {
        var path = config["Memory:Embedding:CachePath"] ?? "memory-embeddings.db";
        _connStr = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        // No I/O here: the file is only created once the semantic layer is actually used.
    }

    private SqliteConnection Open() { var c = new SqliteConnection(_connStr); c.Open(); return c; }

    private void EnsureLoaded()
    {
        if (Volatile.Read(ref _loaded) == 1) return;
        lock (_mem)
        {
            if (_loaded == 1) return;
            using var c = Open();
            using (var ddl = c.CreateCommand())
            {
                ddl.CommandText = @"
                    CREATE TABLE IF NOT EXISTS emb (memory_id INTEGER NOT NULL, model TEXT NOT NULL, stamp INTEGER NOT NULL, vec BLOB NOT NULL, PRIMARY KEY(memory_id, model));
                    CREATE TABLE IF NOT EXISTS skill_emb (skill_id INTEGER NOT NULL, model TEXT NOT NULL, stamp INTEGER NOT NULL, vec BLOB NOT NULL, PRIMARY KEY(skill_id, model));";
                ddl.ExecuteNonQuery();
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT memory_id, model, stamp, vec FROM emb";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    _mem[(r.GetInt32(0), r.GetString(1))] = (r.GetInt64(2), FromBlob((byte[])r[3]));
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT skill_id, model, stamp, vec FROM skill_emb";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    _skillMem[(r.GetInt32(0), r.GetString(1))] = (r.GetInt64(2), FromBlob((byte[])r[3]));
            }
            Volatile.Write(ref _loaded, 1);
        }
    }

    public bool TryGet(int memoryId, string model, long stamp, out float[] vec)
    {
        EnsureLoaded();
        if (_mem.TryGetValue((memoryId, model), out var e) && e.Stamp == stamp) { vec = e.Vec; return true; }
        vec = Array.Empty<float>();
        return false;
    }

    public void Put(IEnumerable<(int Id, long Stamp, float[] Vec)> items, string model)
    {
        EnsureLoaded();
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO emb(memory_id, model, stamp, vec) VALUES ($id, $m, $s, $v)";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pM = cmd.Parameters.Add("$m", SqliteType.Text);
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pV = cmd.Parameters.Add("$v", SqliteType.Blob);
        foreach (var (id, stamp, vec) in items)
        {
            pId.Value = id; pM.Value = model; pS.Value = stamp; pV.Value = ToBlob(vec);
            cmd.ExecuteNonQuery();
            _mem[(id, model)] = (stamp, vec);
        }
        tx.Commit();
    }

    public bool TryGetSkill(int skillId, string model, long stamp, out float[] vec)
    {
        EnsureLoaded();
        if (_skillMem.TryGetValue((skillId, model), out var e) && e.Stamp == stamp) { vec = e.Vec; return true; }
        vec = Array.Empty<float>();
        return false;
    }

    public void PutSkills(IEnumerable<(int Id, long Stamp, float[] Vec)> items, string model)
    {
        EnsureLoaded();
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO skill_emb(skill_id, model, stamp, vec) VALUES ($id, $m, $s, $v)";
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pM = cmd.Parameters.Add("$m", SqliteType.Text);
        var pS = cmd.Parameters.Add("$s", SqliteType.Integer);
        var pV = cmd.Parameters.Add("$v", SqliteType.Blob);
        foreach (var (id, stamp, vec) in items)
        {
            pId.Value = id; pM.Value = model; pS.Value = stamp; pV.Value = ToBlob(vec);
            cmd.ExecuteNonQuery();
            _skillMem[(id, model)] = (stamp, vec);
        }
        tx.Commit();
    }

    private static byte[] ToBlob(float[] v) { var b = new byte[v.Length * 4]; Buffer.BlockCopy(v, 0, b, 0, b.Length); return b; }
    private static float[] FromBlob(byte[] b) { var v = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, v, 0, b.Length); return v; }
}
