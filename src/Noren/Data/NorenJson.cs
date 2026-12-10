using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Noren.Domain;

namespace Noren.Data;

/// <summary>
/// JSON に書く・JSON から読む型 (ソース生成。Native AOT では反射で型を読めないので、使う型はここに並べる)。
/// 名前の付け方は Web の既定 (camelCase・大小を区別せずに読む) で、反射で読み書きしていたときと同じ形になる
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(List<ShopLink>))]
[JsonSerializable(typeof(JsonObject))]
internal sealed partial class NorenJson : JsonSerializerContext
{
    /// <summary>本文が JSON のリクエスト (application/json; charset=utf-8)</summary>
    public static JsonContent Content(JsonObject body) => JsonContent.Create(body, Default.JsonObject);
}
