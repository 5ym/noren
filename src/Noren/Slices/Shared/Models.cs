using Microsoft.AspNetCore.Mvc.Razor;
using Noren.Data;
using Noren.Domain;

namespace Noren.Slices.Shared;

/// <summary>値段 (Price.cshtml)</summary>
public sealed record PriceModel(Product Product, bool Large = false);

/// <summary>注文の明細と合計 (OrderItems.cshtml)</summary>
public sealed record OrderItemsModel(IReadOnlyList<OrderItem> Items, long Amount);

/// <summary>説明の編集 (RichEditor.cshtml)。Value は sanitize 済みの HTML。Form を渡すと、外にある form (id) の欄として送る</summary>
public sealed record RichEditorModel(string Value, string Name = "description", string Label = "説明", string? Form = null);

/// <summary>スタッフ画面と管理画面の頭 (WorkHead.cshtml)。Page に Title と noindex を入れる。Current は今の画面のタブの href</summary>
public sealed record WorkHeadModel(PageSlice Page, string Area, string Title, string? Current = null, Func<object?, HelperResult>? Child = null);
