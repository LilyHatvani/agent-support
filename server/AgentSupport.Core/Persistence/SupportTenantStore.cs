using Dapper;
using AgentSupport.Core.Tenants;
using Npgsql;

namespace AgentSupport.Core.Persistence;

/// <summary><see cref="ISupportTenantStore"/> over <c>support.vw_support_tenants</c> and <c>support.fn_set_tenant_issuer</c>.</summary>
public sealed class SupportTenantStore(NpgsqlDataSource dataSource) : ISupportTenantStore
{
    private const string Columns =
        "tenant_id, key, kind, guild_id, state, discoverable, identity_issuer, capability_source, attachment_ceiling_bytes";

    public async Task<SupportTenant?> GetByIssuerAsync(string issuer, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(issuer);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QueryFirstOrDefaultAsync<TenantRow>(new CommandDefinition(
            $"SELECT {Columns} FROM support.vw_support_tenants WHERE identity_issuer = @issuer",
            new { issuer }, cancellationToken: cancellationToken));
        return row is null ? null : ToTenant(row);
    }

    public async Task<SupportTenant?> GetByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QueryFirstOrDefaultAsync<TenantRow>(new CommandDefinition(
            $"SELECT {Columns} FROM support.vw_support_tenants WHERE key = @key",
            new { key }, cancellationToken: cancellationToken));
        return row is null ? null : ToTenant(row);
    }

    public async Task<SupportTenant?> GetByIdAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QueryFirstOrDefaultAsync<TenantRow>(new CommandDefinition(
            $"SELECT {Columns} FROM support.vw_support_tenants WHERE tenant_id = @tenantId",
            new { tenantId }, cancellationToken: cancellationToken));
        return row is null ? null : ToTenant(row);
    }

    public async Task<SetIssuerResult> SetIssuerAsync(string key, string issuer, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(issuer);
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            var changed = await connection.QuerySingleAsync<bool>(new CommandDefinition(
                "SELECT changed FROM support.fn_set_tenant_issuer(@key, @issuer)", new { key, issuer }, cancellationToken: cancellationToken));
            return changed ? SetIssuerResult.Set : SetIssuerResult.AlreadySet;
        }
        catch (PostgresException ex) when (SupportDb.Refusal(ex) is { } refusal)
        {
            return refusal.Status switch
            {
                404 => SetIssuerResult.NotFound,
                409 => SetIssuerResult.Conflict,
                _ => throw refusal,
            };
        }
    }

    /// <summary>
    /// Creates the integrated tenant under <paramref name="key"/> when it doesn't exist (provisioning, its issuer unset):
    /// true when it was made now. Refused (409) when a community has the key or another integrated tenant exists.
    /// </summary>
    public Task<bool> EnsureIntegratedAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        return SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            return await connection.QuerySingleAsync<bool>(new CommandDefinition(
                "SELECT created FROM support.fn_support_ensure_integrated_tenant(@key)", new { key }, cancellationToken: cancellationToken));
        });
    }

    private static SupportTenant ToTenant(TenantRow row) => new()
    {
        Id = row.tenant_id,
        Key = row.key,
        Kind = row.kind switch
        {
            "integrated" => SupportTenantKind.Integrated,
            "community" => SupportTenantKind.Community,
            _ => throw new InvalidOperationException($"Unknown tenant kind '{row.kind}'."),
        },
        GuildId = SupportDb.FromDb(row.guild_id),
        State = row.state switch
        {
            "provisioning" => SupportTenantState.Provisioning,
            "active" => SupportTenantState.Active,
            "suspended" => SupportTenantState.Suspended,
            _ => throw new InvalidOperationException($"Unknown tenant state '{row.state}'."),
        },
        Discoverable = row.discoverable,
        IdentityIssuer = row.identity_issuer,
        CapabilitySource = row.capability_source switch
        {
            "adapter" => SupportCapabilitySource.Adapter,
            "members" => SupportCapabilitySource.Members,
            _ => throw new InvalidOperationException($"Unknown capability source '{row.capability_source}'."),
        },
        AttachmentCeilingBytes = row.attachment_ceiling_bytes,
    };

#pragma warning disable IDE1006 // snake_case mirrors the view's columns
    private sealed class TenantRow
    {
        public Guid tenant_id { get; init; }
        public string key { get; init; } = "";
        public string kind { get; init; } = "";
        public long? guild_id { get; init; }
        public string state { get; init; } = "";
        public bool discoverable { get; init; }
        public string? identity_issuer { get; init; }
        public string capability_source { get; init; } = "";
        public long attachment_ceiling_bytes { get; init; }
    }
#pragma warning restore IDE1006
}

/// <summary><see cref="ISupportIdentityStore"/> over <c>support.vw_support_identities</c> and <c>fn_support_ensure_identity</c>.</summary>
public sealed class SupportIdentityStore(NpgsqlDataSource dataSource) : ISupportIdentityStore
{
    public Task<Guid> EnsureAsync(Guid tenantId, string issuer, string subject, string? displayName = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(issuer);
        ArgumentException.ThrowIfNullOrEmpty(subject);
        return SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            return await connection.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT support.fn_support_ensure_identity(@tenant_id, @issuer, @subject, @display_name)",
                new { tenant_id = tenantId, issuer, subject, display_name = displayName }, cancellationToken: cancellationToken));
        });
    }

    public async Task<Guid?> FindAsync(string issuer, string subject, CancellationToken cancellationToken = default)
    {
        // A merged identity answers as whom it was merged into, as fn_support_ensure_identity does: the person gate and the
        // platform's people/{sub} reads compare this id with the tickets' requester, which the merge moved.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QueryFirstOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT canonical_identity_id FROM support.vw_support_identities WHERE issuer = @issuer AND subject = @subject",
            new { issuer, subject }, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyDictionary<Guid, Tickets.SupportIdentityName>> GetNamesAsync(
        IReadOnlyCollection<Guid> identityIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identityIds);
        if (identityIds.Count == 0) return new Dictionary<Guid, Tickets.SupportIdentityName>();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<NameRow>(new CommandDefinition(
            "SELECT identity_id, display_name, is_erased, subject, display_refreshed_at FROM support.vw_support_identities WHERE identity_id = ANY(@ids)",
            new { ids = identityIds.Distinct().ToArray() }, cancellationToken: cancellationToken));
        return rows.ToDictionary(r => r.identity_id, r => new Tickets.SupportIdentityName(r.display_name, Erased: r.is_erased)
        {
            Subject = r.is_erased ? null : r.subject,
            RefreshedAt = SupportDb.Utc(r.display_refreshed_at),
        });
    }

#pragma warning disable IDE1006 // snake_case mirrors the view's columns
    private sealed class NameRow
    {
        public Guid identity_id { get; init; }
        public string? display_name { get; init; }
        public bool is_erased { get; init; }
        public string subject { get; init; } = "";
        public DateTime? display_refreshed_at { get; init; }
    }
#pragma warning restore IDE1006
}

/// <summary><see cref="ISupportCategoryStore"/> over <c>support.vw_support_categories</c> and the category functions.</summary>
public sealed class SupportCategoryStore(NpgsqlDataSource dataSource) : ISupportCategoryStore
{
    private const string Columns = "category_id, name, description, emoji, is_active, sort_order, default_priority, accepts_intake";

    public Task<IReadOnlyList<SupportCategoryRecord>> ListAsync(Guid tenantId, bool includeInactive, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync<IReadOnlyList<SupportCategoryRecord>>(dataSource, tenantId, async (connection, transaction) =>
            (await connection.QueryAsync<CategoryRow>(new CommandDefinition(
                $"SELECT {Columns} FROM support.vw_support_categories WHERE tenant_id = @tenant_id AND (is_active OR @include_inactive) " +
                "ORDER BY sort_order, name",
                new { tenant_id = tenantId, include_inactive = includeInactive }, transaction, cancellationToken: cancellationToken)))
            .Select(ToCategory).ToArray(), cancellationToken);

    public Task<SupportCategoryRecord?> GetAsync(Guid tenantId, Guid categoryId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QueryFirstOrDefaultAsync<CategoryRow>(new CommandDefinition(
                $"SELECT {Columns} FROM support.vw_support_categories WHERE tenant_id = @tenant_id AND category_id = @category_id",
                new { tenant_id = tenantId, category_id = categoryId }, transaction, cancellationToken: cancellationToken));
            return row is null ? null : ToCategory(row);
        }, cancellationToken);

    public Task<Guid> CreateAsync(Guid tenantId, SupportCategoryChange category, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(category);
        ArgumentException.ThrowIfNullOrWhiteSpace(category.Name, nameof(category));
        return SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT support.fn_support_create_category(@tenant_id, @name, @description, @emoji, @sort_order, @default_priority, @accepts_intake)",
                new
                {
                    tenant_id = tenantId,
                    name = category.Name,
                    description = category.Description,
                    emoji = category.Emoji,
                    sort_order = category.SortOrder ?? 0,
                    default_priority = category.DefaultPriority ?? "normal",
                    accepts_intake = category.AcceptsIntake ?? true,
                }, transaction, cancellationToken: cancellationToken)), cancellationToken);
    }

    public Task UpdateAsync(Guid tenantId, Guid categoryId, SupportCategoryChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        return SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT support.fn_support_update_category(@tenant_id, @category_id, @name, @description, @emoji, @sort_order, " +
                "@default_priority, @accepts_intake, @is_active)",
                new
                {
                    tenant_id = tenantId,
                    category_id = categoryId,
                    name = change.Name,
                    description = change.Description,
                    emoji = change.Emoji,
                    sort_order = change.SortOrder,
                    default_priority = change.DefaultPriority,
                    accepts_intake = change.AcceptsIntake,
                    is_active = change.IsActive,
                }, transaction, cancellationToken: cancellationToken)), cancellationToken);
    }

    public Task<bool> DeactivateAsync(Guid tenantId, Guid categoryId, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<bool>(new CommandDefinition(
                "SELECT support.fn_support_deactivate_category(@tenant_id, @category_id)",
                new { tenant_id = tenantId, category_id = categoryId }, transaction, cancellationToken: cancellationToken)), cancellationToken);

    private static SupportCategoryRecord ToCategory(CategoryRow row) => new()
    {
        Id = row.category_id,
        Name = row.name,
        Description = row.description,
        Emoji = row.emoji,
        IsActive = row.is_active,
        SortOrder = row.sort_order,
        DefaultPriority = row.default_priority,
        AcceptsIntake = row.accepts_intake,
    };

#pragma warning disable IDE1006 // snake_case mirrors the view's columns
    private sealed class CategoryRow
    {
        public Guid category_id { get; init; }
        public string name { get; init; } = "";
        public string? description { get; init; }
        public string? emoji { get; init; }
        public bool is_active { get; init; }
        public int sort_order { get; init; }
        public string default_priority { get; init; } = "normal";
        public bool accepts_intake { get; init; }
    }
#pragma warning restore IDE1006
}
