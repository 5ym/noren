using System.Collections;
using System.Diagnostics.CodeAnalysis;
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
///
/// Native AOT でトリムされても動くように、反射で読む型は型引数で受ける (DynamicallyAccessedMembers で、
/// 匿名型のプロパティと行の型のコンストラクタとプロパティを残させる)。Execute は引数の型を推論できるのでそのまま渡す。
/// 行の型を書く Query・ExecuteScalar・QuerySingleOrDefault は型引数を 2 つは推論できないので、引数を <see cref="Args{T}"/> で包む
/// </summary>
public static class Sql
{
    const DynamicallyAccessedMemberTypes ArgMembers = DynamicallyAccessedMemberTypes.PublicProperties;
    const DynamicallyAccessedMemberTypes RowMembers = DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.NonPublicConstructors;

    /// <summary>型ごとの公開のプロパティ (一度だけ読む)</summary>
    static class PropsOf<[DynamicallyAccessedMembers(ArgMembers)] T>
    {
        public static readonly PropertyInfo[] All = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance);
    }

    /// <summary>SQL の引数 (匿名型の値と、そのプロパティ)。<see cref="Args{T}"/> で作る</summary>
    public readonly record struct SqlArgs(object Value, PropertyInfo[] Props);

    /// <summary>匿名型の引数を包む (Query・ExecuteScalar・QuerySingleOrDefault に渡す)。包んだものをもう一度渡したら、包み直さずにそのまま返す (Execute の型引数の版に SqlArgs を渡したとき)</summary>
    public static SqlArgs Args<[DynamicallyAccessedMembers(ArgMembers)] T>(T value) where T : notnull => value is SqlArgs args ? args : new(value, PropsOf<T>.All);

    static SqliteCommand Command(SqliteConnection c, string sql, SqlArgs? args, SqliteTransaction? tx)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        if (args is { } a)
        {
            foreach (var p in a.Props)
            {
                var value = p.GetValue(a.Value);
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

    public static int Execute(this SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, null, tx);
        return cmd.ExecuteNonQuery();
    }

    public static int Execute(this SqliteConnection c, string sql, SqlArgs? args, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, args, tx);
        return cmd.ExecuteNonQuery();
    }

    public static int Execute<[DynamicallyAccessedMembers(ArgMembers)] TArgs>(this SqliteConnection c, string sql, TArgs args, SqliteTransaction? tx = null) where TArgs : notnull
    {
        using var cmd = Command(c, sql, Args(args), tx);
        return cmd.ExecuteNonQuery();
    }

    public static T ExecuteScalar<T>(this SqliteConnection c, string sql, SqlArgs? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, args, tx);
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? default! : (T)To(value, typeof(T));
    }

    public static List<T> Query<[DynamicallyAccessedMembers(RowMembers)] T>(this SqliteConnection c, string sql, SqlArgs? args = null, SqliteTransaction? tx = null)
    {
        using var cmd = Command(c, sql, args, tx);
        using var reader = cmd.ExecuteReader();
        var props = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(i => props.GetValueOrDefault(reader.GetName(i))).ToArray();
        var rows = new List<T>();
        while (reader.Read())
        {
            // required のプロパティも、ここでは反射で入れる (列が全部そろう前提の SELECT だけで使う)
            var row = (T)Activator.CreateInstance(typeof(T), nonPublic: true)!;
            for (var i = 0; i < columns.Length; i++)
            {
                if (columns[i] is not { } p) continue;
                // NULL は参照型と Nullable には null を入れる。null の入らない値型は作ったときの既定値 (0・false) のまま
                if (reader.IsDBNull(i))
                {
                    if (!p.PropertyType.IsValueType || Nullable.GetUnderlyingType(p.PropertyType) is not null) p.SetValue(row, null);
                    continue;
                }
                p.SetValue(row, To(reader.GetValue(i), p.PropertyType));
            }
            rows.Add(row);
        }
        return rows;
    }

    public static T? QuerySingleOrDefault<[DynamicallyAccessedMembers(RowMembers)] T>(this SqliteConnection c, string sql, SqlArgs? args = null) where T : class =>
        c.Query<T>(sql, args).SingleOrDefault();

    /// <summary>SQLite の値 (long・double・string・byte[]。NULL でないもの) を、入れる先の型に合わせる。</summary>
    static object To(object value, Type type)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (target.IsInstanceOfType(value)) return value;
        if (target == typeof(bool)) return Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0;
        return Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }
}
