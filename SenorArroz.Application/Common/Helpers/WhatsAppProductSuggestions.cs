using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Domain.Entities;

namespace SenorArroz.Application.Common.Helpers;

public static class WhatsAppProductSuggestions
{
    public sealed record CatalogProduct(int Id, string Name, string? Family, string? Role, string? Presentation,
        int? ServesMin, int? ServesMax, int Price, int? GroupId = null);
    public const int PriceChoiceGroupId = 0;

    public sealed record ChoiceOffer(string Name, CatalogProduct[] Products, bool ChicharronVariants = false, int? UnitPrice = null,
        string? Question = null)
    {
        public int? GroupId => UnitPrice.HasValue ? PriceChoiceGroupId
            : Products.All(p => p.GroupId.HasValue) ? Products[0].GroupId : null;
        public bool IsChicharronPair => ChicharronVariants && Products.Length == 2
            && ChicharronPresentation(Products[0]) is { } first && ChicharronPresentation(Products[1]) is { } second
            && first.Family == second.Family && first.Size == second.Size && first.WithChicharron != second.WithChicharron;
    }
    public sealed record Match(CatalogProduct? Product, int Quantity, string? Reply, bool Clarification = false,
        ChoiceOffer? Offer = null, string? KitchenNote = null, string? Label = null, PriceReply? Prices = null,
        ReservationSchedule? Schedule = null);
    public sealed record ReservationSchedule(DateTime ReservedFor, DateTime PrepareAt);
    public sealed record PriceReply(CatalogProduct[] Products, string? Question = null)
    {
        public string Format(IEnumerable<CatalogProduct> available)
        {
            var rows = PriceList(available.Take(12));
            return rows.Length == 0 ? "Por ahora no hay presentaciones disponibles."
                : Question is null ? rows : $"{Question}\n{rows}";
        }
    }

    public static IQueryable<CatalogProduct> Catalog(IQueryable<Product> products) =>
        products.AsNoTracking().Where(p => p.Active)
        .Select(p => new CatalogProduct(p.Id, p.Name, p.CommercialProfile == null ? null : p.CommercialProfile.Name,
            p.Category.StorefrontRole, p.StorefrontVariantLabel, p.ServesPeopleMin, p.ServesPeopleMax, p.Price, p.CommercialProfileId));

    private const string Sizes = @"personal(?:es)?|duos?|trios?|familiares|familiar|super(?:\s*familiar(?:es)?)?s?";
    private const string Counts = @"[0-9]+|un|una|uno|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez";
    private const string Portions = @"porcion(?:es)?";
    private const string CapacityRange = $@"(?<min>{Counts})\b(?:\s+(?:a|hasta|o)\s+(?<max>{Counts})\b)?";
    private const string CapacityWithPara = $@"para\s+{CapacityRange}(?:\s+(?:personas?|{Portions})|(?=[,.!\s]*(?:(?:por favor|porfa|gracias)\b)?[.!?\s]*$))";
    private const string PreferredCapacity = $@"\b(?:{CapacityWithPara}|{CapacityRange}\s+personas?)\b";
    private const string ExplicitCapacity = $@"\b(?:{CapacityWithPara}|(?:de\s+)?{CapacityRange}\s+(?:personas?|{Portions}))\b";
    private const string Capacity = $@"(?:{ExplicitCapacity}|\b(?<singlePortion>porcion)\b)";
    private const string Correction = @"\b(?:no\s+(?:me\s+)?(?:quiero|manda|mandes|necesito|agregues|pongas|es|era)|mejor|en vez|cambi\w*|quit\w*|cancel\w*|corrij\w*|perdon|reemplaz\w*|ya no|ni|solo era|en lugar|era|sin adiciones|sin papas|sin yuca)\b";
    private const string Chicharron = @"(?:con|sin)\s+chich\w*";
    private const string ToastedChicharron = @"chicharr(?:on|oncitos?)\s+(?:bien\s+)?tostad(?:o|os|ito|itos)";
    private const string MoneyAmount = @"(?:\d{1,3}\s*(?:mil|k)\b|\d{1,3}(?:[., ]\d{3}){1,2}(?!\d)|\d{4,7}\b)";
    private const string QuotedAmount = $@"\$?\s*(?<amount>{MoneyAmount}|[1-9]\d\b)(?![.,]\d)(?:\s*(?:cop|pesos)\b)?";
    private const string PriceContinuation = @"(?:(?:(?:el|la)\s+)?de\s+)?\$?\s*" + MoneyAmount;
    private const string RicePresentation = $@"(?:{Sizes}|{Capacity})";
    private const string RiceSpecification = $@"(?:{RicePresentation}(?:\s+{Chicharron})?|{Chicharron})";
    private const string PriceQuestion = @"\b(?:a\s+como|cuanto|cuesta\w*|valen?|precio(?:s)?|que valor|cotiz\w*)\b";
    private const string SpecificationPrice = $@"{RiceSpecification}\s+(?:de\s+)?\$?\s*{MoneyAmount}";
    private static readonly Regex RicePrice = new($@"(?<![\p{{L}}\d])(?:\$\s*)?(?<amount>{MoneyAmount})(?:\s*(?:cop|pesos)\b)?(?![\p{{L}}\d.,]\d)");
    private static readonly Regex PriceOnlySelection = new(
        $@"^(?:(?<intent>quiero|dame|deme|mandame|enviame|me\s+(?:das|da|mandas|envias)|me\s+llevo)\s+)?(?:(?<quantity>{Counts})\s+)?(?:(?<rice>arroz|arroces)\s+)?(?:(?<article>el|la|los|las)\s+)?(?:(?<relation>de|del)\s+)?\$?\s*(?<amount>{MoneyAmount})(?:\s*(?:cop|pesos)\b)?(?:[,.!\s]+(?:por favor|porfa|gracias))?[.!?\s]*$");
    private static readonly Regex RiceContinuation = new($@"^(?:y\s+)?(?:{SpecificationPrice}|{RiceSpecification}|{PriceContinuation})(?:[,.!\s]+(?:por favor|porfa|gracias))?[.!\s]*$");
    private static readonly Regex PresentationOnly = new($@"^¿?(?:(?:el|la|un|una)\s+)?(?:arroz\s+)?{RicePresentation}(?:\s+de)?[.?!\s]*$");
    private static readonly Regex RiceWithoutFamily = new($@"^¿?(?:(?:quiero|dame|me\s+puedes?\s+(?:traer|enviar|mandar|dar))\s+)?(?:(?:(?:el|un)\s+)?arroz\s+{RiceSpecification}|{Capacity}\s+de\s+arroz)[.?!\s]*$");
    private static readonly Regex PresentationQuote = new($@"^¿?(?:cuanto\s+(?:vale|cuesta)|que\s+(?:precio|valor)\s+tiene)(?:\s+(?:el|la))?\s+{RicePresentation}[.?!\s]*$");
    private static readonly Regex SeparateRiceDetailLine = new($@"\r?\n(?=[ \t]*(?:{SpecificationPrice}|{RiceSpecification}|{PriceContinuation})(?:[ \t]*(?:cop|pesos))?[.!]?[ \t]*(?:\r?\n|$))");
    private static readonly Regex BeverageVolume = new(@"\b\d+ml\b");
    private static readonly Regex VariantAnswer = new($@"^(?<variant>{Chicharron})(?:[,.!\s]+(?:por favor|porfa|gracias))?[.!\s]*$");
    private static readonly Regex VariantPriceAnswer = new(
        $@"^(?:ah[,.!\s]+)?(?:bueno[,.!\s]+)?(?:(?:este|ese|esta|esa)\s+es\s+)?(?:(?:el|la)\s+de\s+|de\s+)?{QuotedAmount}(?:[,.!\s]+(?:que\s+(?:traiga|venga\s+con)\s+)?(?<note>{ToastedChicharron}))?(?:[,.!\s]+(?:por favor|porfa|gracias))?[.!\s]*$");
    private static readonly Regex VariantQuotedPrice = new(
        $@"(?<![\w.,])(?:(?<variant>{Chicharron})\s*[:·–-]\s*{QuotedAmount}|{QuotedAmount}\s+(?:(?:va|es)\s+)?(?<variant>{Chicharron}))");
    private static readonly Regex BeverageRequest = new($@"^¿?(?:y\s+)?(?:(?:quiero|dame|me\s+das|tienes|tienen|hay)\s+)?(?:(?:{Counts}|la|el)\s+)?(?:gaseosa|bebida)(?:\s+(?:de\s+)?(?<size>\d+ml|mega))?(?:[,.!\s]+(?:por favor|porfa|gracias))?[.!?\s]*$");
    private static readonly Regex OrderConfirmation = new(@"[\s,.;]*¿?\b(?:se puede|es posible|esta bien)\s*\?\s*$");
    private static readonly Regex StreetAddress = new(@"\b(?:(?:calle|carrera|transversal|diagonal|avenida)\s+|(?:cra?|cl)\.?\s*)\d[^\r\n]*");
    private static readonly Regex KitchenInstruction = new($@"\b(?:sin\s+(?:cilantro|cebolla|ajo|salsa)|salsa\s+aparte|{ToastedChicharron})\b");
    private static readonly Regex KitchenInstructionOnly = new($@"^{KitchenInstruction}(?:\s+(?:por favor|porfa))?[.!?\s]*$");
    private static readonly Regex AbbreviatedPrice = new($@"\bde\s+\$?\s*(?<price>[1-9]\d)\b(?=\s*(?:{Chicharron}\s*)?(?:(?:por favor|porfa|gracias)\b)?[.!?\s]*$)");
    private static readonly Regex RiceContinuationPrice = new($@"^(?:(?:el|la)\s+)?de\s+\$?\s*(?:{MoneyAmount}|[1-9]\d)[.!?\s]*$");
    private static readonly Regex OtherRicePrice = new($@"^(?<quantity>{Counts}|otro|otra)\s+(?:cajas?\s+)?de\s+(?<price>\$?\s*{MoneyAmount})(?:[.!\s]+(?:por favor|porfa|gracias))?[.!\s]*$");
    private static readonly Regex LargestRice = new(@"\b(?:(?:pero\s+)?d?el\s+)?mas\s+grande\b");
    private static readonly Regex ThanksForProduct = new(@"\bgracias\s+por\s+(?:el|la|los|las|tu|su)\s+[^.!?;\r\n,]+?(?=\s+y\s+(?:quiero|dame|mandame|enviame|agrega\w*)\b|[.!?;\r\n,]|$)");
    private static readonly Regex PriceWithoutFamily = new(@"^(?:el|la)\s+de\s+\$?\s*(?<price>[1-9]\d)\s*[.!?]*$");
    private static readonly Regex OtherRiceSize = new($@"^otr[oa]\s+(?:arroz\s+)?(?<size>{RiceSpecification})[.!\s]*$");
    private static readonly Regex PickupTime = new(@"[\s,.;]+¿?(?:(?:sera posible|puedo|podemos)\s+)?(?:pasar|recoger)(?:\s+a\s+recoger)?\s+(?<time>a\s+las\s+\d{1,2}(?::[0-5]\d)?(?:\s*[ap]\.?\s*m\.?)?(?:\s+en\s+punto)?)(?:\s+por\s+(?:ellos?|el pedido))?[.!?\s]*$");
    private static readonly Regex DeliveryOrderLead = new(
        @"^(?:(?:hola|(?:muy\s+)?buen[oa]s?\s+(?:dias|tardes|noches)|¿?como\s+est(?:a|as|an)\?|(?:hazme|hagame)\s+un\s+favor)[,.!?\s]+)*¿?para\s+(?:pedir\s+un\s+domicilio|(?:hacer\s+un\s+)?pedido\s+(?:en|a)\s+domicilio)\b[,.\s]*(?:(?:por favor|porfa)[,.\s]+)?(?:de\s+)?");
    private static readonly Regex Greeting = new(
        @"^(?:(?:hola+|(?:muy\s+)?buen[oa]s?\s+(?:dias|tardes|noches)|¿?como\s+(?:est(?:a|as|an)|va(?:s)?)\s*\?)[,.!;\s?]+)+");
    private static readonly Regex DirectRiceOrder = new(
        @"^¿?(?:(?:por favor|porfa)\s*[, ]\s*)?(?:para\s+pedir|quiero|quisiera|necesito|dame|deme|mandame|enviame|me\s+(?:das|da|envias|envia|mandas|manda|puedes?\s+(?:traer|enviar|mandar|dar|vender)))\b");
    private static readonly Regex SpokenOrderLead = new(@"^(?:mira[,. ]+)?(?:es\s+que\s+)?(?:yo\s+)?(?=necesito\b)");
    private static readonly Regex RiceSideSeparator = new($@"\s+con\s+(?=(?:(?:{Counts}|unos|unas)\s+)?(?:papas|yuca)\b)");
    private static readonly CultureInfo Colombian = CultureInfo.GetCultureInfo("es-CO");
    private static readonly ConditionalWeakTable<CatalogProduct, string> CatalogNames = new();
    private static readonly ConditionalWeakTable<CatalogProduct, string> CatalogFamilies = new();

    internal static bool HasPickupRequest(string normalized) => PickupTime.IsMatch(normalized);

    public static IReadOnlyList<Match> Find(string text, IReadOnlyList<CatalogProduct> catalog)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4096) return [];
        var normalized = Greeting.Replace(SeparateRiceDetailLine.Replace(Normalize(text), " "), "");
        if (normalized.Contains("necesito", StringComparison.Ordinal))
            normalized = SpokenOrderLead.Replace(normalized, "");
        if (normalized.Contains("gracias por", StringComparison.Ordinal))
            normalized = ThanksForProduct.Replace(normalized, "").Trim();
        if (Regex.IsMatch(normalized, Correction))
            return [];

        var deliveryOrder = DeliveryOrderLead.Match(normalized);
        if (deliveryOrder.Success) normalized = normalized[deliveryOrder.Length..];
        var pickup = PickupTime.Match(normalized);
        var pickupTomorrow = pickup.Success && Regex.IsMatch(normalized, @"\bmanana\b");
        if (pickup.Success) normalized = normalized[..pickup.Index];
        normalized = OrderConfirmation.Replace(normalized, "");
        normalized = StreetAddress.Replace(normalized, "").Trim();
        if (FindPriceOnly(normalized, catalog) is { } byPrice) return [byPrice];
        if (BeverageRequest.Match(normalized) is { Success: true } beverage)
        {
            var size = beverage.Groups["size"].Value;
            var options = catalog.Where(p => p.Role == "beverage"
                && (size.Length == 0 || BeverageHasVolume(p, size == "mega" ? "3000ml" : size)))
                .OrderBy(p => p.Name).ToArray();
            if (options.Length > 0)
            {
                var prices = new PriceReply(options, "¿Cuál bebida prefieres?");
                return [new(null, 1, prices.Format(options), Label: "Opciones de bebida", Prices: prices)];
            }
        }

        var priceQuestion = Regex.IsMatch(normalized, PriceQuestion);
        var riceQuestion = !priceQuestion && (!deliveryOrder.Success && !DirectRiceOrder.IsMatch(normalized)
            && (normalized.Contains('?') || normalized.Contains('¿'))
            || Regex.IsMatch(normalized, @"\b(?:tienen|tienes|hay|ingredientes|trae|contiene|opciones|recomiend\w*)\b"));
        if (riceQuestion && (!Regex.IsMatch(normalized, Capacity)
            || Regex.IsMatch(normalized, @"\b(?:ingredientes|trae|contiene|incluye\w*|cebolla|ajo|alerg\w*|combos?|domicilio|envio|direccion|pago)\b"))) return [];

        var exact = catalog.Where(p => Contains(normalized, CatalogName(p))).ToArray();
        var fragments = exact.Length == 1 && !Regex.IsMatch(normalized, @"[,;\n+]")
            && Regex.Matches(normalized, @"\by\b").Count == Regex.Matches(CatalogName(exact[0]), @"\by\b").Count
            ? new[] { normalized }
            : Regex.Split(Regex.Replace(normalized, @"\bcon\s+y\s+sin\b", "con o sin"), @"(?<!\d),|,(?!\d)|[;\n+]+|\s+y\s+");

        var families = catalog.GroupBy(FamilyOf).Where(group => group.Key.Length > 0)
            .OrderByDescending(group => group.Key.Length).ToArray();
        var matches = CompleteRiceFragments(fragments, families)
            .SelectMany(fragment => SplitRiceSides(fragment, families))
            .Select(fragment => FindFragment(fragment.Trim(), families, priceQuestion, riceQuestion)).OfType<Match>().ToList();
        if (matches.Count == 0 && RiceWithoutFamily.IsMatch(normalized)) return [Clarify("¿Cuál arroz prefieres?")];
        if (pickup.Success && matches.Any(m => m.Product?.Role == "rice" || m.Offer?.Products.Any(p => p.Role == "rice") == true))
            matches.Add(new(null, 1, $"¿Confirmamos la recogida {(pickupTomorrow ? "mañana " : "")}{pickup.Groups["time"].Value}?",
                Label: "Confirmar recogida"));
        return matches.GroupBy(m => (m.Product?.Id, m.Reply, m.Clarification,
            Offer: m.Offer is null ? null : string.Join(",", m.Offer.Products.Select(p => p.Id)))).Select(group =>
        {
            var first = group.First();
            if (first.Reply is not null) return first;
            if (group.Select(m => m.KitchenNote).Distinct().Skip(1).Any())
                return Clarify("¿Cuál de las unidades lleva la nota de cocina?");
            var total = group.Sum(m => (long)m.Quantity);
            return total <= 999 ? first with { Quantity = (int)total } : Clarify("¿Cuántas unidades quieres?");
        }).ToArray();
    }

    private static string[] SplitRiceSides(string fragment, IReadOnlyList<IGrouping<string, CatalogProduct>> catalog)
    {
        var side = RiceSideSeparator.Match(fragment);
        return side.Success && catalog.Any(group => group.Any(p => p.Role == "rice") && Contains(fragment[..side.Index], group.Key))
            ? RiceSideSeparator.Split(fragment) : [fragment];
    }

    private static IEnumerable<string> CompleteRiceFragments(string[] fragments,
        IReadOnlyList<IGrouping<string, CatalogProduct>> catalog)
    {
        var rice = catalog.Where(group => group.Any(p => p.Role == "rice")).Select(group => group.Key).ToArray();
        string? previous = null;
        for (var i = 0; i < fragments.Length; i++)
        {
            var fragment = fragments[i].Trim();
            if (fragment.Length == 0) continue;
            if (previous is not null)
            {
                if (OtherRiceSize.Match(fragment) is { Success: true } other)
                    fragment = $"{previous} {other.Groups["size"].Value}";
                else if (OtherRicePrice.Match(fragment) is { Success: true } priced)
                    fragment = $"{Number(priced.Groups["quantity"].Value) ?? 1} arroz {previous} de {priced.Groups["price"].Value}";
            }
            var families = rice.Where(family => Contains(fragment, family)).Take(2).ToArray();
            previous = families.Length == 1 ? families[0] : null;
            if (previous is not null && i + 1 < fragments.Length && MentionedSizes(fragment).Length == 0
                && !Regex.IsMatch(fragment, Capacity) && PresentationOnly.IsMatch(fragments[i + 1].Trim()))
                fragment += " " + fragments[++i].Trim();
            if (previous is not null && i + 1 < fragments.Length
                && fragments[i + 1].Contains("grande", StringComparison.Ordinal)
                && LargestRice.Match(fragments[i + 1].Trim()) is { Success: true, Index: 0 } largest
                && fragments[i + 1].Trim()[largest.Length..].TrimStart() is { } remainder
                && (remainder.Length == 0 || remainder[0] is '.' or '!' or '?'))
            {
                fragment += " super";
                i++;
            }
            if (previous is not null && i + 1 < fragments.Length && !Regex.IsMatch(fragment, $@"\b{Chicharron}\b")
                && VariantAnswer.IsMatch(fragments[i + 1].Trim())
                && (i + 2 >= fragments.Length || !VariantAnswer.IsMatch(fragments[i + 2].Trim())))
                fragment += " " + fragments[++i].Trim();
            while (previous is not null && i + 1 < fragments.Length && KitchenInstructionOnly.IsMatch(fragments[i + 1].Trim()))
                fragment += " " + fragments[++i].Trim();
            yield return fragment;
        }
    }

    private static Match? FindPriceOnly(string text, IReadOnlyList<CatalogProduct> catalog)
    {
        var selection = PriceOnlySelection.Match(text.TrimStart('¿', ' '));
        if (!selection.Success)
        {
            var abbreviated = PriceWithoutFamily.Match(text.TrimStart('¿', ' '));
            if (!abbreviated.Success || ReadRicePrice(abbreviated.Groups["price"].Value + "mil") is not int abbreviatedPrice)
                return null;
            var options = catalog.Where(p => p.Price == abbreviatedPrice).OrderBy(p => p.Id).ToArray();
            return options.Length > 0 ? new(null, 1, null, Offer: PriceOffer(abbreviatedPrice, options))
                : Clarify("¿Qué producto buscas? No encuentro ese precio en el catálogo.");
        }
        var rice = selection.Groups["rice"].Success;
        var quantity = selection.Groups["quantity"];
        var explicitChoice = selection.Groups["relation"].Success && (selection.Groups["article"].Success || quantity.Success);
        if (!rice && !explicitChoice && !selection.Groups["intent"].Success) return null;
        if (ReadRicePrice(selection.Groups["amount"].Value) is not int price) return null;

        var count = quantity.Success ? Number(quantity.Value) : 1;
        if (count is not (> 0 and <= 999)) return Clarify("¿Me confirmas la cantidad que quieres?");
        var matches = catalog.Where(p => p.Price == price && (!rice || p.Role == "rice")).OrderBy(p => p.Id).ToArray();
        return matches.Length switch
        {
            0 => Clarify("¿Qué producto buscas? No encuentro ese precio en el catálogo."),
            1 => new(matches[0], count.Value, null),
            _ => new(null, count.Value, null, Offer: PriceOffer(price, matches))
        };
    }

    private static ChoiceOffer PriceOffer(int price, CatalogProduct[] products) =>
        new($"Productos de ${price.ToString("N0", Colombian)}", products, UnitPrice: price);

    public static string? ChoiceQuestion(ChoiceOffer offer, int quantity)
    {
        if (offer.Question is not null) return offer.Question;
        if (offer.UnitPrice is not int price) return offer.IsChicharronPair ? ChicharronChoiceQuestion(offer.Name, quantity) : null;
        var formatted = price.ToString("N0", Colombian);
        if (offer.Products.Length == 1)
        {
            var name = PriceChoiceLabel(offer.Products[0].Name);
            return quantity == 1 ? $"¿Confirmas {name} por ${formatted}?"
                : $"¿Confirmas {quantity} unidades de {name} a ${formatted} cada una?";
        }
        return quantity == 1 ? $"¿Cuál de estas opciones de ${formatted} prefieres?"
            : $"¿Cuál de estas opciones de ${formatted} prefieres para las {quantity} unidades?";
    }

    public static string PriceChoiceLabel(string name) => name.StartsWith("Arroz ", StringComparison.OrdinalIgnoreCase)
        ? Colombian.TextInfo.ToTitleCase(name[6..]) : name;

    public static string ChicharronLabel(bool withChicharron) => withChicharron ? "Con chicharrón" : "Sin chicharrón";

    public static string ChoiceLabelWithPrice(string label, int price) => $"{label} · ${price.ToString("N0", Colombian)}";

    public static string ChicharronChoiceQuestion(string name, int quantity) => quantity == 1
        ? $"Para {name}, ¿lo prefieres con o sin chicharrón?"
        : $"Para las {quantity} unidades de {name}, ¿las prefieres con o sin chicharrón?";

    public static bool IsRiceClarification(string message)
    {
        var text = Normalize(message);
        return (text.Contains('?') || text.Contains('¿') || Regex.IsMatch(text, @"^(?:que|cual)\s+(?:tamano|presentacion|arroz|sabor)\b"))
            && Regex.IsMatch(text, $@"\b(?:tamano|presentacion|{Portions}|personas|(?:cual|que)\s+arroz|(?:cual|que)\s+sabor)\b")
            && !Regex.IsMatch(text, @"\b(?:direccion|barrio|domicilio|pago|total|enviar|entrega)\b");
    }

    public static bool IsGreetingOnly(string message) => message.Length <= 40
        && Regex.IsMatch(Normalize(message), @"^(?:hola|buenas|buenos dias|buenas tardes|buenas noches)[.!,\s]*$");

    public static bool IsVariantContinuation(string initial, string quote, string answer, IReadOnlyList<CatalogProduct> catalog)
    {
        if (!VariantAnswer.IsMatch(Normalize(answer)) || !OffersBothVariants(Normalize(quote))) return false;
        var context = ChicharronContext(initial, catalog);
        return context is { Family: not null, Size: not null } && context == ChicharronContext(quote, catalog);
    }

    public static bool IsRiceFamilyQuestion(string question, string answer, IReadOnlyList<CatalogProduct> catalog)
    {
        var text = Normalize(question);
        if (!text.EndsWith('?') || !text.TrimStart('¿').StartsWith("de ", StringComparison.Ordinal)) return false;
        var selection = Normalize(answer);
        return catalog.Where(product => product.Role == "rice").Select(FamilyOf).Distinct()
            .Any(family => family.Length > 0 && Contains(selection, family)
                && Regex.IsMatch(text, $@"^¿?de\s+(?:arroz\s+)?{Regex.Escape(family)}\s*\?$"));
    }

    private static bool OffersBothVariants(string text) =>
        Regex.IsMatch(text, @"\bcon\s+chich\w*\s*[:·–-]\s*\$") && Regex.IsMatch(text, @"\bsin\s+chich\w*\s*[:·–-]\s*\$");

    public static string? CompleteFromOffer(string answer, string offer, string? previous,
        IReadOnlyList<CatalogProduct> catalog, int? offeredQuantity)
    {
        var normalized = Normalize(answer);
        var quote = Normalize(offer);
        var variant = VariantAnswer.Match(normalized);
        var byPrice = VariantPriceAnswer.Match(normalized);
        if (byPrice.Success || variant.Success && OffersBothVariants(quote))
        {
            var (family, size) = ChicharronContext(quote, catalog);
            var prior = Normalize(previous ?? "");
            var previousContext = ChicharronContext(previous, catalog);
            var chosen = variant.Groups["variant"].Value;
            var note = byPrice.Groups["note"].Value;
            if (byPrice.Success)
            {
                family ??= previousContext.Family;
                if (family is null) return null;
                size ??= previousContext.Size;
                var selection = ResolveVariantPrice(byPrice, quote, catalog, family, size);
                if (selection is null || note.Length > 0 && !selection.Value.WithChicharron) return null;
                size = selection.Value.Size;
                chosen = selection.Value.WithChicharron ? "con chicharron" : "sin chicharron";
            }
            if (family is null || size is null) return null;
            if (Regex.IsMatch(prior, Correction) || (previousContext.Family is not null && previousContext.Family != family)
                || (previousContext.Size is not null && previousContext.Size != size)
                || catalog.Any(p => p.Role == "rice" && FamilyOf(p) is { Length: > 0 } name
                    && name != family && (Contains(prior, name) || byPrice.Success && Contains(quote, name)))) return null;
            var quantity = offeredQuantity;
            if (quantity is null && Contains(prior, family))
            {
                var priorMatches = Find(previous!, catalog);
                var priorMatch = priorMatches.Count == 1 ? priorMatches[0] : null;
                if (priorMatch is { Quantity: > 0 })
                {
                    quantity = priorMatch.Quantity;
                    return $"{quantity} arroz {family} {size} {chosen} {priorMatch.KitchenNote} {note}";
                }
                var beforeFamily = prior[..prior.IndexOf(family, StringComparison.Ordinal)];
                var counts = Regex.Matches(beforeFamily, $@"\b(?:{Counts})\b");
                if (counts.Count > 1) return null;
                if (counts.Count == 1) quantity = Number(counts[0].Value);
            }
            if (quantity is < 1 or > 999) return null;
            return $"{quantity ?? 1} arroz {family} {size} {chosen} {note}";
        }

        var volumeOptions = BeverageVolume.Matches(quote).Select(m => m.Value).Distinct().ToArray();
        var volume = volumeOptions.Length == 1 ? volumeOptions[0]
            : volumeOptions.Length == 0 && Contains(quote, "mega") ? "3000ml" : null;
        if (volume is null || BeverageVolume.IsMatch(normalized) || Regex.IsMatch(normalized, Correction)) return null;
        var names = catalog.Where(p => p.Role == "beverage" && BeverageHasVolume(p, volume))
            .Select(FamilyOf).Where(name => name.Length > 0 && Contains(quote, name) && Contains(normalized, name)).Distinct().ToArray();
        if (names.Length != 1 || !Regex.IsMatch(normalized,
            $@"^(?:y\s+)?(?:(?:{Counts}|la|el)\s+)?(?:(?:gaseosa|bebida)\s+(?:de\s+)?)?{Regex.Escape(names[0])}(?:\s+(?:zero|cero|sin\s+azucar))?(?:[,.!\s]+(?:por favor|porfa|gracias))?[.!\s]*$"))
            return null;
        return $"{normalized.TrimEnd('.', '!')} {volume}";
    }

    private static (string Size, bool WithChicharron)? ResolveVariantPrice(System.Text.RegularExpressions.Match answer,
        string quote, IReadOnlyList<CatalogProduct> catalog, string family, string? size)
    {
        var price = ReadQuotedAmount(answer.Groups["amount"].Value);
        var options = VariantQuotedPrice.Matches(quote).Select(m => (
            Price: ReadQuotedAmount(m.Groups["amount"].Value),
            WithChicharron: m.Groups["variant"].Value.StartsWith("con ", StringComparison.Ordinal))).Distinct().ToArray();
        if (price is null || options.Length != 2 || options[0].WithChicharron == options[1].WithChicharron
            || options.Count(o => o.Price == price) != 1) return null;

        var products = options.Select(option => catalog
            .Select(p => (p.Price, Presentation: ChicharronPresentation(p)))
            .Where(p => p.Price == option.Price && p.Presentation is { } variant && variant.Family == family
                && variant.WithChicharron == option.WithChicharron && (size is null || variant.Size == size))
            .Take(2).ToArray()).ToArray();
        if (products.Any(p => p.Length != 1) || products[0][0].Presentation!.Value.Size != products[1][0].Presentation!.Value.Size)
            return null;
        return (products[0][0].Presentation!.Value.Size, options.Single(o => o.Price == price).WithChicharron);
    }

    private static int? ReadQuotedAmount(string amount) => ReadRicePrice(amount.Length == 2 ? amount + "mil" : amount);

    public static (string? Family, string? Size) ChicharronContext(string? message, IEnumerable<CatalogProduct> catalog)
    {
        if (string.IsNullOrWhiteSpace(message)) return (null, null);
        var text = Normalize(message);
        if (Regex.IsMatch(text, Correction)) return (null, null);
        var families = catalog.Where(x => x.Role == "rice").Select(FamilyOf).Distinct()
            .Where(x => x.Length > 0 && Contains(text, x)).ToArray();
        if (families.Length > 1 || families.Length == 1 && families[0] is not ("paisa" or "ropa vieja"))
            return (null, null);
        var sizes = MentionedSizes(text);
        return (families.SingleOrDefault(), sizes.Length == 1 ? sizes[0] : null);
    }

    public static (string Family, string Size, bool WithChicharron)? ChicharronPresentation(CatalogProduct product)
    {
        if (product.Role != "rice") return null;
        var family = FamilyOf(product);
        if (family is not ("paisa" or "ropa vieja")) return null;
        var sizes = ProductSizes(product);
        return sizes.Length == 1 ? (family, sizes[0], WithChicharron(product)) : null;
    }

    private static string[] MentionedSizes(string text) =>
        Regex.Matches(text, $@"\b(?:{Sizes})\b").Select(m => CanonicalSize(m.Value)).Distinct().ToArray();

    private static string[] ProductSizes(CatalogProduct product) => MentionedSizes(Normalize(product.Presentation + " " + product.Name));

    public static string? CompleteRice(string text, string continuation, IReadOnlyList<CatalogProduct> catalog, bool allowPrice = true)
    {
        if (text.Length + continuation.Length >= 4096) return null;
        var tail = Normalize(continuation);
        var head = Normalize(text);
        if (!allowPrice && (RicePrice.IsMatch(head) || RicePrice.IsMatch(tail) || RiceContinuationPrice.IsMatch(tail))) return null;
        var families = catalog.Where(p => p.Role == "rice").Select(FamilyOf).Where(family => family.Length > 0).Distinct().ToArray();
        if (Regex.Match(head, ExplicitCapacity) is { Success: true } statedCapacity
            && (PresentationOnly.IsMatch(head) || Regex.IsMatch(head, @"\b(?:arroz|cajas?|pedido)\b"))
            && !families.Any(family => Contains(head, family))
            && families.Any(family => Regex.IsMatch(tail,
                $@"^(?:si[,.!\s]+)?(?:de\s+)?(?:arroz\s+)?{Regex.Escape(family)}(?:\s+{Chicharron})?[.!?\s]*$")))
        {
            var count = Regex.Match(head, $@"\b(?<count>{Counts})\s+cajas?\b");
            var selection = Regex.Replace(tail.TrimEnd('.', '!', '?'), @"^(?:si[,.!\s]+)?(?:de\s+)?(?:arroz\s+)?", "");
            return $"{Number(count.Groups["count"].Value) ?? 1} arroz {selection} {statedCapacity.Value}";
        }
        if (PresentationOnly.IsMatch(head)
            && families.Any(family => Regex.IsMatch(tail, $@"^(?:(?:quiero|dame)\s+)?(?:(?:el|la|un|una)\s+)?(?:arroz\s+)?{Regex.Escape(family)}[.!\s]*$")))
            return CompleteRice(continuation, text, catalog, allowPrice);
        if (!RiceContinuation.IsMatch(tail) && !RiceContinuationPrice.IsMatch(tail)
            && !PresentationOnly.IsMatch(tail) && !PresentationQuote.IsMatch(tail)) return null;
        if (Regex.IsMatch(head, $@"{Correction}|\b(?:otro|otra)\b")
            || ((MentionedSizes(head).Length > 0 || Regex.IsMatch(head, Capacity))
                && (MentionedSizes(tail).Length > 0 || Regex.IsMatch(tail, Capacity)))
            || (Regex.IsMatch(head, $@"\b{Chicharron}\b") && Regex.IsMatch(tail, $@"\b{Chicharron}\b"))
            || (RicePrice.IsMatch(head) && RicePrice.IsMatch(tail))) return null;

        if (families.Count(family => Contains(head, family)) != 1) return null;
        var previous = Find(text, catalog);
        var addsVariantToPrice = VariantAnswer.IsMatch(tail) && (RicePrice.IsMatch(head) || AbbreviatedPrice.IsMatch(head));
        if (previous.Count != 1 || previous[0].Product is not null && !addsVariantToPrice
            || previous[0].Reply is not null && !previous[0].Clarification)
            return null;

        var merged = text.TrimEnd(' ', '.', ',', '!') + " " + Regex.Replace(tail, @"^y\s+", "");
        var matches = Find(merged, catalog);
        if (matches.Count != 1) return null;
        var match = matches[0];
        return match.Product is { Role: "rice" } || match.Offer?.Products.All(p => p.Role == "rice") == true
            || match.Clarification && match.Reply != previous[0].Reply ? merged : null;
    }

    private static Match? FindFragment(string text, IReadOnlyList<IGrouping<string, CatalogProduct>> catalog, bool priceQuestion, bool riceQuestion)
    {
        if (text.Length == 0) return null;
        var families = catalog.Where(group => Contains(text, group.Key)).ToArray();
        if (families.Length == 0) return null;

        var family = families[0];
        if (families.Skip(1).Any(other => !Contains(family.Key, other.Key))) return null;
        var products = family.ToArray();
        var remaining = ReplaceTerm(text, family.Key);
        ChoiceOffer? offer = null;
        string? kitchenNote = null;
        var rice = products.Any(p => p.Role == "rice");
        if (riceQuestion && !rice) return null;
        if (rice)
        {
            var allVariants = products;
            var prices = RicePrice.Matches(remaining).Where(m => IsUnitPrice(remaining, m)).ToArray();
            if (prices.Length > 1) return Clarify("¿Qué precio unitario buscas?");
            var price = prices.SingleOrDefault();
            var abbreviated = AbbreviatedPrice.Match(remaining);
            var confirmPrice = price is null && abbreviated.Success && IsUnitPrice(remaining, abbreviated);
            var expectedPrice = price is not null ? ReadRicePrice(price.Groups["amount"].Value)
                : confirmPrice ? ReadRicePrice(abbreviated.Groups["price"].Value + "mil") : null;
            if (price is not null)
                remaining = remaining.Remove(price.Index, price.Length).Insert(price.Index, " ");
            else if (confirmPrice)
                remaining = remaining.Remove(abbreviated.Index, abbreviated.Length).Insert(abbreviated.Index, " ");

            var variants = products.Select(WithChicharron).Distinct().ToArray();
            if (variants.Length > 1)
            {
                var with = Regex.IsMatch(text, @"\bcon\s+chich\w*\b");
                var without = Regex.IsMatch(text, @"\bsin\s+chich\w*\b");
                if (with != without && !Regex.IsMatch(text, @"\bcon\s+o\s+sin\b"))
                    products = products.Where(p => WithChicharron(p) == with).ToArray();
            }
            else if ((Regex.IsMatch(text, @"\bcon\s+chich\w*\b") && !variants[0])
                || (Regex.IsMatch(text, @"\bsin\s+chich\w*\b") && variants[0]))
            {
                return Clarify("¿Me confirmas la variante que prefieres?");
            }

            remaining = Regex.Replace(remaining, @"\b(?:(?:con\s+o\s+sin|con|sin)\s+chich\w*)\b", " ");
            var instructions = KitchenInstruction.Matches(remaining).Select(m => m.Value.StartsWith("chicharr", StringComparison.Ordinal)
                ? "Chicharrón bien tostado" : char.ToUpper(m.Value[0], Colombian) + m.Value[1..]).Distinct().ToArray();
            if (instructions.Length > 0)
            {
                kitchenNote = string.Join(", ", instructions);
                remaining = KitchenInstruction.Replace(remaining, " ");
            }
            if (remaining.Contains("grande", StringComparison.Ordinal))
                remaining = LargestRice.Replace(remaining, "super");
            var sizes = MentionedSizes(remaining);
            if (sizes.Length > 1) return Clarify("¿Qué tamaño prefieres?");
            var mega = sizes.Length == 0 && Regex.IsMatch(remaining, @"\bmega\b");
            var size = mega ? "super" : sizes.SingleOrDefault();
            if (size is not null)
                remaining = Regex.Replace(remaining, $@"\b(?:{Sizes}|mega)\b", " ");

            var capacity = remaining.Contains("para", StringComparison.Ordinal) || remaining.Contains("persona", StringComparison.Ordinal)
                ? Regex.Match(remaining, PreferredCapacity) : System.Text.RegularExpressions.Match.Empty;
            if (!capacity.Success) capacity = Regex.Match(remaining, ExplicitCapacity);
            if (!capacity.Success) capacity = Regex.Match(remaining, @"\b(?<singlePortion>porcion)\b");
            int? requestedCapacity = null;
            if (capacity.Success)
            {
                var min = capacity.Groups["singlePortion"].Success ? 1 : Number(capacity.Groups["min"].Value);
                var max = capacity.Groups["max"].Success ? Number(capacity.Groups["max"].Value) : min;
                if (min is not > 0 || max is not > 0 || max < min) return Clarify("¿Para cuántas personas lo necesitas?");
                if (!capacity.Groups["singlePortion"].Success || size is null)
                {
                    requestedCapacity = min;
                    products = products.Where(p => p.ServesMin <= min && p.ServesMax >= max).ToArray();
                    allVariants = allVariants.Where(p => p.ServesMin <= min && p.ServesMax >= max).ToArray();
                }
                remaining = remaining.Remove(capacity.Index, capacity.Length).Insert(capacity.Index, " ");
            }
            if (size is not null)
            {
                products = products.Where(p => ProductSizes(p).Contains(size)).ToArray();
                allVariants = allVariants.Where(p => ProductSizes(p).Contains(size)).ToArray();
            }
            if (expectedPrice is int unitPrice)
            {
                products = products.Where(p => p.Price == unitPrice).ToArray();
                if (products.Length == 0)
                {
                    var priced = allVariants.Where(p => p.Price == unitPrice).Take(2).ToArray();
                    var pricedSize = priced.Length == 1 ? ChicharronPresentation(priced[0])?.Size : null;
                    var pair = pricedSize is null ? [] : allVariants.Where(p => ChicharronPresentation(p)?.Size == pricedSize)
                        .OrderBy(WithChicharron).ToArray();
                    var conflict = new ChoiceOffer($"{Colombian.TextInfo.ToTitleCase(family.Key)} · {SizeLabel(pricedSize ?? "")}",
                        pair, ChicharronVariants: true);
                    if (!conflict.IsChicharronPair || conflict.GroupId is null)
                        return Clarify($"¿Me confirmas la presentación? El precio de $ {unitPrice.ToString("N0", Colombian)} no coincide con el catálogo.");
                    offer = conflict;
                    products = pair;
                }
            }
            if (requestedCapacity is int people && products.Any(p => p.ServesMin == people))
                products = products.Where(p => p.ServesMin == people).ToArray();
            if (products.Length == 0)
                return Clarify("¿Qué tamaño prefieres?");
            if (offer is null && size is null && !capacity.Success && expectedPrice is null)
            {
                if (priceQuestion)
                {
                    var presentations = new PriceReply(products.OrderBy(p => p.ServesMax).ThenBy(WithChicharron).ThenBy(p => p.Price).ToArray());
                    return new(null, 1, presentations.Format(presentations.Products), Prices: presentations);
                }
                if (products.Select(WithChicharron).Distinct().Count() > 1)
                    return Clarify("¿Qué tamaño prefieres y lo quieres con o sin chicharrón?");
                if (products.Length < 2 || products.Any(p => p.GroupId is null))
                    return Clarify("¿Qué tamaño prefieres?");
                var group = products[0].Family ?? products[0].Name;
                offer = new(group, products.OrderBy(p => p.ServesMax).ThenBy(p => p.Price).ThenBy(p => p.Id).ToArray(),
                    Question: $"¿Qué presentación de {group} prefieres?");
            }
            else if (offer is null && (products.Length > 1 || mega || confirmPrice
                && !(DirectRiceOrder.IsMatch(text) && Regex.IsMatch(text, $@"\b{Chicharron}\b"))))
            {
                var name = Colombian.TextInfo.ToTitleCase(family.Key);
                var offeredSizes = products.SelectMany(ProductSizes).Distinct().ToArray();
                if (offeredSizes.Length == 1) name += $" · {SizeLabel(offeredSizes[0])}";
                var options = products.OrderBy(p => p.ServesMax).ThenBy(WithChicharron).ThenBy(p => p.Id).ToArray();
                var variantQuestion = mega ? $"¿Te refieres al Súper de {Colombian.TextInfo.ToTitleCase(family.Key)}?" : null;
                offer = expectedPrice is int priceForOptions ? PriceOffer(priceForOptions, options)
                    : new(name, options, options.Select(WithChicharron).Distinct().Count() > 1, Question: variantQuestion);
            }
        }
        else if (family.Key is "papas" or "yuca")
        {
            var packs = Regex.Matches(remaining, family.Key == "yuca"
                ? @"\bx\s*(?<size>\d+)\b|\b(?<size>\d+)\s+unidades?\b"
                : @"\b(?<size>\d+)\s*(?:g|gr|grs|gramos?)\b").ToArray();
            if (packs.Length > 1) return Clarify("¿Qué presentación prefieres?");
            if (packs.Length == 0)
            {
                var name = family.Key == "yuca" ? "Yucas" : "Papas";
                offer = new(name, products.OrderBy(p => p.Price).ThenBy(p => p.Id).ToArray());
            }
            else
            {
                var size = packs[0].Groups["size"].Value;
                products = products.Where(p => Regex.IsMatch(Normalize(p.Presentation ?? p.Name),
                    $@"(?<!\d){Regex.Escape(size)}(?!\d)")).ToArray();
                remaining = remaining.Remove(packs[0].Index, packs[0].Length).Insert(packs[0].Index, " ");
            }
        }
        else if (products.All(p => p.Role == "beverage"))
        {
            var (productMatch, quantityText) = MatchBeverage(family.Key, remaining, products);
            if (productMatch is null) return Clarify("¿Qué presentación de la bebida prefieres?");
            products = [productMatch];
            remaining = quantityText;
        }
        else
        {
            products = products.Where(p => Contains(text, CatalogName(p))).ToArray();
        }

        if (offer is null && products.Length != 1) return Clarify("¿Qué presentación prefieres?");
        if (priceQuestion && offer is not { GroupId: not null, IsChicharronPair: true } && offer?.Question is null)
        {
            if (offer is not null)
                return new(null, 1, string.Join("\n", offer.Products.Select(p => $"{p.Name} · $ {p.Price.ToString("N0", Colombian)}")));
            var product = products[0];
            return new(product, 1, $"{product.Name} cuesta $ {product.Price.ToString("N0", Colombian)}.");
        }
        if (Regex.IsMatch(remaining, @"\b(?:sin|extra|aparte|agregale|quitale)\b")) return null;
        remaining = Regex.Replace(remaining, Capacity, " ");
        remaining = Regex.Replace(remaining, $@"\b(?:{Counts})\s+(?:minutos?|horas?|am|pm)\b", " ");
        if (Regex.IsMatch(remaining, @"\b(?:calle|carrera|diagonal|transversal|direccion)\b")) return null;
        if (Regex.IsMatch(remaining, @"(?:^|\s)[+-]\s*\d|\d[.,/]\d|\bmedia?\b|\b(?:o|entre|aprox\w*|varias?|varios)\b"))
            return Clarify("¿Me confirmas la cantidad que quieres?");
        var quantities = Regex.Matches(remaining, $@"\b(?:{Counts})\b").Select(m => Number(m.Value)).ToArray();
        if (quantities.Length > 1 || (quantities.Length == 1 && quantities[0] is not > 0))
            return Clarify("¿Me confirmas la cantidad que quieres?");
        return new(offer is null ? products[0] : null, quantities.Length == 1 ? quantities[0]!.Value : 1,
            null, Offer: offer, KitchenNote: kitchenNote);
    }

    private static bool IsUnitPrice(string text, System.Text.RegularExpressions.Match match)
    {
        var before = text[..match.Index];
        var after = text[(match.Index + match.Length)..];
        return !Regex.IsMatch(before, @"\b(?:domicilio|envio|transfer\w*|pago|pagar|efectivo|total|presupuesto|hasta|maximo|menos|mas|alrededor)\b")
            && !Regex.IsMatch(after, $@"^\s*(?:unidades?|personas?|{Portions}|gramos?|g|ml|litros?|minutos?|horas?|am|pm|de\s+(?:domicilio|envio|vuelto))\b")
            && !Regex.IsMatch(text, @"\b(?:calle|carrera|diagonal|transversal|direccion)\b");
    }

    private static int? ReadRicePrice(string amount)
    {
        if (!int.TryParse(Regex.Replace(amount, @"\D", ""), out var value)) return null;
        if (Regex.IsMatch(amount, @"(?:mil|k)$")) value *= 1000;
        return value >= 1000 ? value : null;
    }

    private static (CatalogProduct? Product, string Remaining) MatchBeverage(
        string family, string text, IReadOnlyList<CatalogProduct> products)
    {
        text = NormalizeBeverageVariant(text);
        text = Regex.Replace(text, @"\bmega\b", "3000ml");
        if (text.Contains("1.5", StringComparison.Ordinal) || text.Contains("1,5", StringComparison.Ordinal))
            text = Regex.Replace(text, @"(?<![\d.,])1[.,]5(?![\d.,])", "1500ml");
        var volumes = BeverageVolume.Matches(text).Select(match => match.Value).Distinct().ToArray();
        if (volumes.Length > 1) return (null, text);
        var volume = volumes.SingleOrDefault();
        var zero = Contains(text, "zero");
        var remaining = BeverageVolume.Replace(ReplaceTerm(text, "zero"), " ");

        var presentations = products.Select(product =>
        {
            var name = NormalizeBeverageVariant(ReplaceTerm(CatalogName(product), family));
            var presentation = NormalizeBeverageVariant(Normalize(product.Presentation ?? ""));
            var description = Regex.Replace(BeverageVolume.Replace(ReplaceTerm(name, "zero"), " "), @"\s+", " ").Trim();
            return (Product: product, Detail: name + " " + presentation, Description: description);
        }).ToArray();
        var described = presentations.Where(choice => choice.Description.Length > 0 && Contains(remaining, choice.Description)).ToArray();
        var choices = (described.Length > 0 ? described : presentations).Where(choice => Contains(choice.Detail, "zero") == zero
            && (volume is null || Contains(choice.Detail, volume))).ToArray();
        if (choices.Length != 1 || volume is null && described.Length == 0
            && (products.Count > 1 || BeverageVolume.IsMatch(choices[0].Detail))) return (null, text);

        var selected = choices[0];
        if (described.Length > 0) remaining = ReplaceTerm(remaining, selected.Description);
        return (selected.Product, remaining);
    }

    private static string CatalogName(CatalogProduct product) => CatalogNames.GetValue(product, static value => Normalize(value.Name));

    private static string FamilyOf(CatalogProduct product) => CatalogFamilies.GetValue(product, ReadFamily);

    private static string ReadFamily(CatalogProduct product)
    {
        var productName = CatalogName(product);
        var name = product.Family is null ? productName : Normalize(product.Family);
        if (product.Role == "rice")
        {
            if (Contains(productName, "ropa vieja")) return "ropa vieja";
            if (Contains(productName, "paisa")) return "paisa";
            return Regex.Replace(Regex.Replace(name, @"\b(?:arroz|(?:con|sin)\s+chich\w*)\b", " "),
                $@"\b(?:{Sizes})\b", " ").Trim();
        }
        if (product.Role == "addition" && Contains(name, "papas")) return "papas";
        if (product.Role == "addition" && Contains(name, "yuca")) return "yuca";
        if (product.Role == "beverage") return product.Family is null
            ? BeverageVolume.Replace(ReplaceTerm(NormalizeBeverageVariant(name), "zero"), " ").Trim() : name;
        return productName;
    }

    private static bool WithChicharron(CatalogProduct p) => Regex.IsMatch(CatalogName(p), @"\bcon\s+chich\w*\b");
    private static bool BeverageHasVolume(CatalogProduct p, string volume) =>
        Contains(Normalize($"{p.Name} {p.Presentation}"), volume);
    private static string PriceList(IEnumerable<CatalogProduct> products) =>
        string.Join("\n", products.Select(p => $"{p.Name} · $ {p.Price.ToString("N0", Colombian)}"));
    private static Match Clarify(string reply) => new(null, 0, reply, true);
    private static bool Contains(string text, string term)
    {
        if (term.Length == 0) return false;
        for (var index = text.IndexOf(term, StringComparison.Ordinal); index >= 0;
            index = text.IndexOf(term, index + 1, StringComparison.Ordinal))
        {
            var end = index + term.Length;
            if ((index == 0 || !char.IsLetterOrDigit(text[index - 1]))
                && (end == text.Length || !char.IsLetterOrDigit(text[end]))) return true;
        }
        return false;
    }
    private static string ReplaceTerm(string text, string term) => Regex.Replace(text, TermPattern(term), " ");
    private static string TermPattern(string term) => $@"(?<![\p{{L}}\d]){Regex.Escape(term)}(?![\p{{L}}\d])";
    private static string NormalizeBeverageVariant(string text) => Regex.Replace(text, @"\b(?:sin\s+azucar|cero)\b", "zero");

    private static string CanonicalSize(string size) => size.StartsWith("super", StringComparison.Ordinal) ? "super"
        : size == "familiares" ? "familiar" : size == "personales" ? "personal" : size.TrimEnd('s');

    public static string SizeLabel(string size) => size switch
    {
        "super" => "Súper",
        "duo" => "Dúo",
        "trio" => "Trío",
        _ => Colombian.TextInfo.ToTitleCase(size)
    };

    internal static int? Number(string value) => value switch
    {
        "un" or "una" or "uno" => 1, "dos" => 2, "tres" => 3, "cuatro" => 4, "cinco" => 5,
        "seis" => 6, "siete" => 7, "ocho" => 8, "nueve" => 9, "diez" => 10,
        _ => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) ? result : null
    };

    internal static string Normalize(string value)
    {
        // Las equivalencias léxicas proceden de WhatsAppProductSearch y WhatsAppLabReplies.
        var text = new string(value.ToLowerInvariant().Normalize(NormalizationForm.FormD)
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
        text = Regex.Replace(text, @"\b(?:ropa|roa)[\s.]+(?:v(?:ie|i)ja|viejero|viejo|biela)\b|\b(?:trapo|mecha)\s+[vb]iej[oa]\b|\bropavieja\b|\bvieja\s+ropa\b", "ropa vieja");
        text = Regex.Replace(text, @"\bpaiza\b", "paisa");
        text = Regex.Replace(text, @"\b(?:cabornara|carbonera|carbonada)\b", "carbonara");
        text = Regex.Replace(text, @"\b(?:familar|faliliar)\b", "familiar");
        text = Regex.Replace(text, @"\b(con|sin)\s+(?:chillaron|chicarron)\b", "$1 chicharron");
        text = Regex.Replace(text, @"\bcom(?=\s+chich\w*)", "con");
        text = Regex.Replace(text, @"\b(?:el|la)\s+que\s+(?:trae|lleva|viene\s+con)(?=\s+chich\w*)", "con");
        text = Regex.Replace(text, @"\bcombo\s+(?:con|de)\s+costillas?\b", "costicombo");
        text = Regex.Replace(text, @"\bpapitas?(?:\s+fritas)?\b|\bpapas?\s+fritas\b|\bpapas?\b", "papas");
        text = Regex.Replace(text, @"\b(?:yucas?|yu(?:qu|k|gu)itas?)(?:\s+fritas)?\b", "yuca");
        text = Regex.Replace(text, @"\b(\d+)\s*(?:g|gr|grs|gramos?)\b", "$1 g");
        text = Regex.Replace(text, $@"(?<=\d)(?=(?:personas?|{Portions}|unidades?)\b)", " ");
        text = Regex.Replace(text, @"\bcoca[\s-]*cola\b", "cocacola");
        text = Regex.Replace(text, @"\b(?:(?:1|un)\s+)?litro\s+y\s+medio\b", "1500ml");
        text = Regex.Replace(text, @"\bmedio\s+litro\b", "500ml");
        text = Regex.Replace(text, @"\bun\s+litro\b", "1000ml");
        text = Regex.Replace(text, @"\b(?<amount>\d+(?:[.,]\d{1,3})?)\s*(?<unit>mililitros?|ml|litros?|lts?|l)\b", match =>
        {
            if (!decimal.TryParse(match.Groups["amount"].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var amount)) return match.Value;
            var milliliters = match.Groups["unit"].Value.StartsWith('l') ? amount * 1000 : amount;
            return milliliters is > 0 and <= int.MaxValue && milliliters == decimal.Truncate(milliliters)
                ? $"{(int)milliliters}ml" : match.Value;
        });
        text = Regex.Replace(text, @"\bpet\s*(\d{2,4})(?:\s*ml)?\b", "$1ml");
        return Regex.Replace(text, @"[ \t]+", " ").Trim();
    }
}
