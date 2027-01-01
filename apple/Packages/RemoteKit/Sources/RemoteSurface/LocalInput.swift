/// Hlásí, že uživatel píše nebo hýbe ukazatelem v relaci. iOS nemá, koho by se na to zeptal, a zámek při nečinnosti to
/// potřebuje vědět. Dotyky si hlídá aplikace sama.
public enum LocalInput {
    public static var happened: () -> Void = {}
}
