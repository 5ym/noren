using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Noren.Data;

/// <summary>
/// SQL を流して、行を型に移す小さな道具。Dapper と同じ名前と使い方にしてある
/// (使うのは Query・QuerySingleOrDefault・Execute・ExecuteScalar の 4 つだけなので、Dapper は入れない)。
///
/// 引数は匿名型のプロパティを @名前 で渡す。値が配列なら IN @ids を (@ids0, @ids1, …) に開く。
/// 行は列の名前 (AS で付けた名前) と同じ名前のプロパティに入れる。INTEGER の 0/1 は bool にも入る。
/// </summary>
public static class Sql
{
    static readonly ConcurrentDictionary<Type, PropertyInfo[]> Props = new();

    static PropertyInfo[] PropsOf(Type t) => Props.GetOrAdd(t, x => x.GetProperties(BindingFlags.Public | BindingFlags.Instance));

    static SqliteCommand Command(SqliteConnection c, string sql, object? args, SqliteTransaction? tx)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        if (args is not null)
        {
            foreach (var p in PropsOf(args.GetType()))
            {
                var value = p.GetValue(args);
                if (value is IEnumerable list and not string)
                {
                    var names = new List<string>();
                    var i = 0;
                    foreach (var item in list)
                    {
                        var name = $"@{p.Name}{i++}";
                        names.Add(name);
                        cmd.Parameters.AddWithValue(name, item ?? DBNull.Value);
                    }
                    // 空の IN () は SQLite でも通り、何にも当たらない
                    sql = sql.Replace($"IN @{p.Name}", $"IN ({string.Join(", ", names)})", StringComparison.Ordinal);
                    continue;
                }
                cmd.Parameters.AddWithValue($"@{p.Name}", value ?? DBNull.Value);
            }
        }
        cmd.CommandText = sql;
        return cmd;
    }

    public static int Execute(this SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, args, tx);
        return cmd.ExecuteNonQuery();
    }

    public static T ExecuteScalar<T>(this SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, args, tx);
        return (T)To(cmd.ExecuteScalar(), typeof(T))!;
    }

    public static List<T> Query<T>(this SqliteConnection c, string sql, object? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, args, tx);
        using var reader = cmd.ExecuteReader();
        var props = PropsOf(typeof(T)).Where(p => p.CanWrite).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(i => props.GetValueOrDefault(reader.GetName(i))).ToArray();
        var rows = new List<T>();
        while (reader.Read())
        {
            // required のプロパティも、ここでは反射で入れる (列が全部そろう前提の SELECT だけで使う)
            var row = (T)Activator.CreateInstance(typeof(T), nonPublic: true)!;
            for (var i = 0; i < columns.Length; i++)
            {
                if (columns[i] is not { } p) continue;
                p.SetValue(row, To(reader.IsDBNull(i) ? null : reader.GetValue(i), p.PropertyType));
            }
            rows.Add(row);
        }
        return rows;
    }

    public static T? QuerySingleOrDefault<T>(this SqliteConnection c, string sql, object? args = null) where T : class =>
        c.Query<T>(sql, args).SingleOrDefault();

    /// <summary>SQLite の値 (long・double・string・byte[]・null) を、入れる先の型に合わせる。</summary>
    static object? To(object? value, Type type)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (value is null or DBNull)
            return type.IsValueType && Nullable.GetUnderlyingType(type) is null ? Activator.CreateInstance(type) : null;
        if (target.IsInstanceOfType(value)) return value;
        if (target == typeof(bool)) return Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0;
        return Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }
}
