import Foundation

/// The one error vocabulary every automation entry point shares.
///
/// REST, MDXP, the loopback API and the CLI all answer with the same shape —
/// `{"ok":false,"code":…,"error":…}` — and the HTTP status line is derived from
/// the same case, so a body and its status can never disagree. Kept in its own
/// file (no store, no transport) so transports and their tests can compile it
/// alone instead of pulling the whole app in.
public enum AutomationError: Error, Codable, Sendable {
    case invalidParams(String)
    case unauthorized
    case forbidden
    case notFound(String)
    case conflict(String)
    case idempotencyConflict
    case upstreamFailure(String)
    case internalError(String)

    public var code: String {
        switch self {
        case .invalidParams: return "invalid_params"
        case .unauthorized: return "unauthorized"
        case .forbidden: return "forbidden"
        case .notFound: return "not_found"
        case .conflict: return "conflict"
        case .idempotencyConflict: return "idempotency_conflict"
        case .upstreamFailure: return "upstream_failure"
        case .internalError: return "internal_error"
        }
    }

    public var message: String {
        switch self {
        case .invalidParams(let s): return s
        case .unauthorized: return "Authentication required"
        case .forbidden: return "Permission denied"
        case .notFound(let s): return s
        case .conflict(let s): return s
        case .idempotencyConflict: return "Idempotency key already used with a different request"
        case .upstreamFailure(let s): return s
        case .internalError(let s): return s
        }
    }

    public var httpStatus: Int {
        switch self {
        case .invalidParams: return 400
        case .unauthorized: return 401
        case .forbidden: return 403
        case .notFound: return 404
        case .conflict, .idempotencyConflict: return 409
        case .upstreamFailure: return 502
        case .internalError: return 500
        }
    }

    /// HTTP reason phrase for `httpStatus`.
    public var statusText: String {
        switch httpStatus {
        case 400: return "400 Bad Request"
        case 401: return "401 Unauthorized"
        case 403: return "403 Forbidden"
        case 404: return "404 Not Found"
        case 409: return "409 Conflict"
        case 502: return "502 Bad Gateway"
        default: return "500 Internal Server Error"
        }
    }

    /// The wire body. `reason` lets a transport name the specific cause
    /// (`invalid host`, `missing token`) without inventing another case.
    public func body(reason: String? = nil) -> String {
        let dict: [String: Any] = ["ok": false, "code": code, "error": reason ?? message]
        guard let data = try? JSONSerialization.data(withJSONObject: dict, options: [.sortedKeys]),
              let text = String(data: data, encoding: .utf8) else {
            return #"{"ok":false,"code":"internal_error","error":"error body encoding failed"}"#
        }
        return text
    }

    /// Inverse of `code`. A transport that only holds a serialised response still
    /// needs the status line, and the body (not a contains-check on `"ok":false`)
    /// is what says which status it is.
    public init(code: String, message: String = "") {
        switch code {
        case "unauthorized": self = .unauthorized
        case "forbidden": self = .forbidden
        case "not_found": self = .notFound(message)
        case "conflict": self = .conflict(message)
        case "idempotency_conflict": self = .idempotencyConflict
        case "upstream_failure": self = .upstreamFailure(message)
        case "internal_error": self = .internalError(message)
        default: self = .invalidParams(message)
        }
    }
}
