import Foundation

/// Pole, která tahle verze nezná. Při uložení se zachovají, jinak by starší zařízení mazalo, co nastavilo novější. Pravidla jsou
/// v docs/FORMAT.md.
struct UnknownFields: Hashable, Sendable {
    private var values: [String: JSONValue] = [:]

    init() {}

    /// Ze souboru s připojeními se nepřebírají: po aktualizaci by začala platit bez kontroly.
    init(from decoder: any Decoder, known: Set<String>) throws {
        guard decoder.userInfo[.isImport] == nil else { return }
        let fields = try decoder.container(keyedBy: FieldName.self)
        for name in fields.allKeys where !known.contains(name.stringValue) { values[name.stringValue] = try fields.decode(JSONValue.self, forKey: name) }
    }

    func encode(to encoder: any Encoder, known: Set<String>) throws {
        guard !values.isEmpty else { return }
        var fields = encoder.container(keyedBy: FieldName.self)
        for (name, value) in values where !known.contains(name) { try fields.encode(value, forKey: FieldName(stringValue: name)) }
    }
}

extension CodingUserInfoKey {
    /// Čte se cizí soubor s připojeními.
    static let isImport = CodingUserInfoKey(rawValue: "remoteapps.import")!
}

extension CodingKey where Self: CaseIterable {
    static var names: Set<String> { Set(allCases.map(\.stringValue)) }
}

private struct FieldName: CodingKey {
    let stringValue: String
    var intValue: Int? { nil }

    init(stringValue: String) { self.stringValue = stringValue }
    init?(intValue: Int) { nil }
}

/// Hodnota, kterou aplikace jen přenáší.
private enum JSONValue: Hashable, Sendable {
    case null, flag(Bool), integer(Int64), positive(UInt64), decimal(Decimal), number(Double), text(String)
    case list([JSONValue]), object([String: JSONValue])
}

extension JSONValue: Codable {
    init(from decoder: any Decoder) throws {
        if let fields = try? decoder.container(keyedBy: FieldName.self) {
            self = .object(try Dictionary(uniqueKeysWithValues: fields.allKeys.map { ($0.stringValue, try fields.decode(JSONValue.self, forKey: $0)) }))
            return
        }
        if var items = try? decoder.unkeyedContainer() {
            var list: [JSONValue] = []
            while !items.isAtEnd { list.append(try items.decode(JSONValue.self)) }
            self = .list(list)
            return
        }
        let value = try decoder.singleValueContainer()
        // Od nejpřesnějšího: číslo se při přenosu nesmí zaokrouhlit.
        if value.decodeNil() { self = .null }
        else if let flag = try? value.decode(Bool.self) { self = .flag(flag) }
        else if let integer = try? value.decode(Int64.self) { self = .integer(integer) }
        else if let positive = try? value.decode(UInt64.self) { self = .positive(positive) }
        else if let decimal = try? value.decode(Decimal.self) { self = .decimal(decimal) }
        else if let number = try? value.decode(Double.self) { self = .number(number) }
        else { self = .text(try value.decode(String.self)) }
    }

    func encode(to encoder: any Encoder) throws {
        if case .object(let fields) = self {
            var container = encoder.container(keyedBy: FieldName.self)
            for (name, value) in fields { try container.encode(value, forKey: FieldName(stringValue: name)) }
            return
        }
        var container = encoder.singleValueContainer()
        switch self {
        case .null: try container.encodeNil()
        case .flag(let value): try container.encode(value)
        case .integer(let value): try container.encode(value)
        case .positive(let value): try container.encode(value)
        case .decimal(let value): try container.encode(value)
        case .number(let value): try container.encode(value)
        case .text(let value): try container.encode(value)
        case .list(let value): try container.encode(value)
        case .object: break
        }
    }
}
