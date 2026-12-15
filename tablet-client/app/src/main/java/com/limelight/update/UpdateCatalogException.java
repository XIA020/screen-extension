package com.limelight.update;

/**
 * Typed exception raised when update metadata, URLs, or checksums fail validation.
 */
public final class UpdateCatalogException extends Exception {
    public enum Reason {
        INVALID_CATALOG,
        SOURCE_REJECTED,
        CHECKSUM_MISSING,
        CHECKSUM_MISMATCH,
        SIZE_EXCEEDED
    }

    private final Reason reason;

    public UpdateCatalogException(Reason reason, String message) {
        super(message);
        this.reason = reason;
    }

    public UpdateCatalogException(Reason reason, String message, Throwable cause) {
        super(message, cause);
        this.reason = reason;
    }

    public Reason getReason() {
        return reason;
    }
}
