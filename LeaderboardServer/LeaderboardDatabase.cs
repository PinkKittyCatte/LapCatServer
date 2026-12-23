using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace LapCatCounter.Leaderboard.Server;

public sealed class LeaderboardDatabase
{
    private readonly string connectionString;
    public LeaderboardDatabase(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = full, DefaultTimeout = 5, Pooling = true }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar());
        if (version is not (0 or 1 or 2)) throw new InvalidOperationException("Unsupported leaderboard database schema.");
        command.CommandText = "PRAGMA journal_mode=WAL;";
        command.ExecuteNonQuery();
        using var transaction = db.BeginTransaction();
        command.Transaction = transaction;
        if(version == 0)
        {
            command.CommandText = """
                CREATE TABLE profiles (
                    username TEXT NOT NULL,
                    username_key TEXT PRIMARY KEY,
                    credential_hash BLOB NOT NULL UNIQUE,
                    total_seconds INTEGER NOT NULL DEFAULT 0 CHECK(total_seconds>=0),
                    sessions INTEGER NOT NULL DEFAULT 0 CHECK(sessions>=0)
                );
                """;
            command.ExecuteNonQuery();
        }
        else if(version == 1)
        {
            command.CommandText = """
                ALTER TABLE profiles ADD COLUMN total_seconds INTEGER NOT NULL DEFAULT 0 CHECK(total_seconds>=0);
                ALTER TABLE profiles ADD COLUMN sessions INTEGER NOT NULL DEFAULT 0 CHECK(sessions>=0);
                """;
            command.ExecuteNonQuery();
        }
        command.CommandText = "CREATE INDEX IF NOT EXISTS profiles_total ON profiles(total_seconds DESC,username_key); PRAGMA user_version=2;";
        command.ExecuteNonQuery(); transaction.Commit();
    }
    private SqliteConnection Open() { var db = new SqliteConnection(connectionString); db.Open(); return db; }
    private static byte[] Hash(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));
    private static ProfileReply ReadProfile(SqliteDataReader reader) => new(reader.GetString(0),new(reader.GetInt64(1),reader.GetInt64(2)));
    public ProfileReply? Recover(string code)
    {
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = "SELECT username,total_seconds,sessions FROM profiles WHERE credential_hash=$hash;";
        command.Parameters.AddWithValue("$hash",Hash(code));
        using var reader = command.ExecuteReader(); return reader.Read() ? ReadProfile(reader) : null;
    }
    public ProfileReply? Register(string username, string code)
    {
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO profiles(username,username_key,credential_hash) VALUES($name,$key,$hash) ON CONFLICT DO NOTHING;";
        command.Parameters.AddWithValue("$name",username);
        command.Parameters.AddWithValue("$key",username.ToLowerInvariant());
        command.Parameters.AddWithValue("$hash",Hash(code)); command.ExecuteNonQuery();
        var profile = Recover(code);
        return profile is not null && string.Equals(profile.Username,username,StringComparison.OrdinalIgnoreCase) ? profile : null;
    }
    public bool Update(string code, LeaderboardTotals totals)
    {
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = """
            UPDATE profiles SET total_seconds=MAX(total_seconds,$total),sessions=MAX(sessions,$sessions)
            WHERE credential_hash=$hash;
            """;
        command.Parameters.AddWithValue("$total",totals.TotalSeconds);
        command.Parameters.AddWithValue("$sessions",totals.Sessions);
        command.Parameters.AddWithValue("$hash",Hash(code));
        return command.ExecuteNonQuery()==1;
    }
    public LeaderboardReply Board(string board, ProfileReply? me)
    {
        if(!LeaderboardProtocol.ValidBoard(board)) throw new ArgumentException("Invalid board.");
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = """
            WITH ranked AS (
                SELECT ROW_NUMBER() OVER(ORDER BY total_seconds DESC,username_key ASC) AS rank,
                    username,username_key,total_seconds,sessions FROM profiles
            )
            SELECT rank,username,total_seconds,sessions,username_key=$me FROM ranked
            WHERE rank<=20 OR username_key=$me ORDER BY rank;
            """;
        command.Parameters.AddWithValue("$me",me?.Username.ToLowerInvariant() ?? "");
        var rows = new List<LeaderboardRow>(); using var reader = command.ExecuteReader();
        while(reader.Read()) rows.Add(new(reader.GetInt64(0),reader.GetString(1),reader.GetInt64(2),reader.GetInt64(3),reader.GetBoolean(4)));
        return new(LeaderboardProtocol.ApiMajor,board,rows.ToArray(),me);
    }
    public bool Delete(string code)
    {
        using var db=Open(); using var command=db.CreateCommand();
        command.CommandText="DELETE FROM profiles WHERE credential_hash=$hash;";
        command.Parameters.AddWithValue("$hash",Hash(code)); return command.ExecuteNonQuery()==1;
    }
}
