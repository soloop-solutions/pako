using Sef.Core.Store;

namespace Sef.Local.Data;

public static class LocalSchemaSql
{
    public static readonly string CouponsWriteOnce =
        "CREATE TRIGGER trg_coupons_write_once BEFORE UPDATE ON coupons WHEN "
        + string.Join(" OR ", SignedColumns.Coupons.Select(c => $"OLD.\"{c}\" IS NOT NEW.\"{c}\""))
        + " BEGIN SELECT RAISE(ABORT, 'coupons is write-once: the signed fields cannot be changed'); END;";

    public const string CouponsNoDelete =
        "CREATE TRIGGER trg_coupons_no_delete BEFORE DELETE ON coupons BEGIN SELECT RAISE(ABORT, 'coupons is write-once: DELETE is not allowed'); END;";

    public const string RegisterCertificatesNoUpdate =
        "CREATE TRIGGER trg_register_certificates_no_update BEFORE UPDATE ON register_certificates BEGIN SELECT RAISE(ABORT, 'register_certificates is write-once: UPDATE is not allowed'); END;";

    public const string RegisterCertificatesNoDelete =
        "CREATE TRIGGER trg_register_certificates_no_delete BEFORE DELETE ON register_certificates BEGIN SELECT RAISE(ABORT, 'register_certificates is write-once: DELETE is not allowed'); END;";

    public const string AuditEventsNoUpdate =
        "CREATE TRIGGER trg_audit_events_no_update BEFORE UPDATE ON audit_events BEGIN SELECT RAISE(ABORT, 'audit_events is write-once: UPDATE is not allowed'); END;";

    public const string AuditEventsNoDelete =
        "CREATE TRIGGER trg_audit_events_no_delete BEFORE DELETE ON audit_events BEGIN SELECT RAISE(ABORT, 'audit_events is write-once: DELETE is not allowed'); END;";

    public const string LocalSettingsTenantSetOnce =
        "CREATE TRIGGER trg_local_settings_tenant_set_once BEFORE UPDATE OF \"TenantId\" ON local_settings WHEN OLD.\"TenantId\" IS NOT NULL AND OLD.\"TenantId\" IS NOT NEW.\"TenantId\" BEGIN SELECT RAISE(ABORT, 'local_settings.TenantId is write-once: the bound tenant cannot be changed'); END;";

    public const string LocalSettingsNoDelete =
        "CREATE TRIGGER trg_local_settings_no_delete BEFORE DELETE ON local_settings BEGIN SELECT RAISE(ABORT, 'local_settings is write-once: DELETE is not allowed'); END;";

    public static readonly IReadOnlyList<string> CreateTriggers =
    [
        CouponsWriteOnce, CouponsNoDelete, RegisterCertificatesNoUpdate, RegisterCertificatesNoDelete,
        AuditEventsNoUpdate, AuditEventsNoDelete, LocalSettingsTenantSetOnce, LocalSettingsNoDelete,
    ];

    public static readonly IReadOnlyList<string> DropTriggers =
    [
        "DROP TRIGGER IF EXISTS trg_local_settings_no_delete;",
        "DROP TRIGGER IF EXISTS trg_local_settings_tenant_set_once;",
        "DROP TRIGGER IF EXISTS trg_audit_events_no_delete;",
        "DROP TRIGGER IF EXISTS trg_audit_events_no_update;",
        "DROP TRIGGER IF EXISTS trg_register_certificates_no_delete;",
        "DROP TRIGGER IF EXISTS trg_register_certificates_no_update;",
        "DROP TRIGGER IF EXISTS trg_coupons_no_delete;",
        "DROP TRIGGER IF EXISTS trg_coupons_write_once;",
    ];
}
