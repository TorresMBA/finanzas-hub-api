using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.Infrastructure.Persistence.Configurations.Integrations;

internal sealed class ImportSessionConfiguration : IEntityTypeConfiguration<ImportSession>
{
    public void Configure(EntityTypeBuilder<ImportSession> builder)
    {
        builder.ToTable("import_sessions", Schemas.Integrations, table =>
        {
            table.HasCheckConstraint("ck_import_sessions_format", "format IN ('Csv', 'Bluecoins', 'Ofx', 'Xlsx', 'Template')");
            table.HasCheckConstraint("ck_import_sessions_status", "status IN ('Review', 'Committed', 'Undone')");
        });
        builder.HasKey(session => session.Id);
        builder.Property(session => session.Id).ValueGeneratedNever();
        builder.Property(session => session.Format).HasConversion<string>().HasMaxLength(16);
        builder.Property(session => session.Status).HasConversion<string>().HasMaxLength(16);
        builder.Property(session => session.FileName).HasMaxLength(ImportSession.MaxFileNameLength).IsRequired();
        builder.Property(session => session.FileHash).HasMaxLength(64).IsFixedLength().IsRequired();
        builder.Property<uint>("Version").IsRowVersion();
        builder.HasIndex(session => new { session.WorkspaceId, session.OwnerUserId, session.CreatedAt });

        builder.OwnsMany(session => session.Accounts, accounts =>
        {
            accounts.ToTable("import_accounts", Schemas.Integrations);
            accounts.WithOwner().HasForeignKey("SessionId");
            accounts.HasKey(account => account.Id);

            // The id is given, never generated: without saying so EF takes a row added to an existing owner for one already saved.
            accounts.Property(account => account.Id).ValueGeneratedNever();
            accounts.Property(account => account.SourceName).HasMaxLength(200).IsRequired();
            accounts.Property(account => account.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
            accounts.Property(account => account.CreateAs).HasConversion<string>().HasMaxLength(16);
        });
        builder.Navigation(session => session.Accounts).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.OwnsMany(session => session.Categories, categories =>
        {
            categories.ToTable("import_categories", Schemas.Integrations);
            categories.WithOwner().HasForeignKey("SessionId");
            categories.HasKey(category => category.Id);
            categories.Property(category => category.Id).ValueGeneratedNever();
            categories.Property(category => category.SourceGroup).HasMaxLength(200).IsRequired();
            categories.Property(category => category.SourceName).HasMaxLength(200).IsRequired();
        });
        builder.Navigation(session => session.Categories).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class ImportRecordConfiguration : IEntityTypeConfiguration<ImportRecord>
{
    public void Configure(EntityTypeBuilder<ImportRecord> builder)
    {
        builder.ToTable("import_records", Schemas.Integrations, table =>
            table.HasCheckConstraint("ck_import_records_kind", "kind IN ('Income', 'Expense', 'Transfer', 'OpeningBalance')"));
        builder.HasKey(record => record.Id);
        builder.Property(record => record.Id).ValueGeneratedNever();
        builder.Property(record => record.Kind).HasConversion<string>().HasMaxLength(16);
        builder.Property(record => record.Amount).HasPrecision(18, 2);
        builder.Property(record => record.CounterAmount).HasPrecision(18, 2);
        builder.Property(record => record.Currency).HasMaxLength(3).IsFixedLength();
        builder.Property(record => record.Description).HasMaxLength(120).IsRequired();
        builder.Property(record => record.Note).HasMaxLength(500);
        builder.Property(record => record.SourceAccount).HasMaxLength(200).IsRequired();
        builder.Property(record => record.SourceCounterAccount).HasMaxLength(200);
        builder.Property(record => record.SourceCategoryGroup).HasMaxLength(200);
        builder.Property(record => record.SourceCategory).HasMaxLength(200).IsRequired();
        builder.Property(record => record.Labels).HasMaxLength(500).IsRequired();
        builder.Property(record => record.Error).HasMaxLength(200);
        builder.Ignore(record => record.SignedAmount);

        // The lines are staging of their import: discarding it takes them along.
        builder.HasOne<ImportSession>().WithMany().HasForeignKey(record => record.SessionId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(record => new { record.SessionId, record.Line });
    }
}

internal sealed class CategorizationRuleConfiguration : IEntityTypeConfiguration<CategorizationRule>
{
    public void Configure(EntityTypeBuilder<CategorizationRule> builder)
    {
        builder.ToTable("categorization_rules", Schemas.Integrations);
        builder.HasKey(rule => rule.Id);
        builder.Property(rule => rule.Id).ValueGeneratedNever();
        builder.Property(rule => rule.Pattern).HasMaxLength(CategorizationRule.MaxPatternLength).IsRequired();
        builder.Property(rule => rule.PatternKey).HasMaxLength(CategorizationRule.MaxPatternLength * 2).IsRequired();
        builder.Property<uint>("Version").IsRowVersion();

        // One rule per text; the handler checks first to answer with a clear error.
        builder.HasIndex(rule => new { rule.WorkspaceId, rule.OwnerUserId, rule.PatternKey }).IsUnique().HasDatabaseName("ix_categorization_rules_owner_pattern");
    }
}

internal sealed class BluecoinsSyncConfiguration : IEntityTypeConfiguration<BluecoinsSync>
{
    /// <summary>The column each list keeps to know which synchronisation it is of.</summary>
    private const string Owner = "SyncId";

    public void Configure(EntityTypeBuilder<BluecoinsSync> builder)
    {
        builder.ToTable("bluecoins_syncs", Schemas.Integrations);
        builder.HasKey(sync => sync.Id);
        builder.Property(sync => sync.Id).ValueGeneratedNever();
        builder.Property<uint>("Version").IsRowVersion();
        builder.HasIndex(sync => new { sync.WorkspaceId, sync.OwnerUserId }).IsUnique().HasDatabaseName("ix_bluecoins_syncs_owner");
        builder.Property(sync => sync.BaseCurrency).HasMaxLength(3);

        builder.OwnsMany(sync => sync.Accounts, accounts =>
        {
            accounts.ToTable("bluecoins_accounts", Schemas.Integrations);
            accounts.WithOwner().HasForeignKey(Owner);
            accounts.HasKey(account => account.Id);
            accounts.Property(account => account.Id).ValueGeneratedNever();
            accounts.HasIndex(Owner, nameof(BluecoinsAccountMap.ExternalId)).IsUnique();
            accounts.HasIndex(Owner, nameof(BluecoinsAccountMap.AccountId)).IsUnique();
        });
        builder.Navigation(sync => sync.Accounts).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.OwnsMany(sync => sync.Categories, categories =>
        {
            categories.ToTable("bluecoins_categories", Schemas.Integrations);
            categories.WithOwner().HasForeignKey(Owner);
            categories.HasKey(category => category.Id);
            categories.Property(category => category.Id).ValueGeneratedNever();
            categories.HasIndex(Owner, nameof(BluecoinsCategoryMap.ExternalId), nameof(BluecoinsCategoryMap.IsIncome)).IsUnique();
        });
        builder.Navigation(sync => sync.Categories).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class BluecoinsLinkConfiguration : IEntityTypeConfiguration<BluecoinsLink>
{
    public void Configure(EntityTypeBuilder<BluecoinsLink> builder)
    {
        builder.ToTable("bluecoins_links", Schemas.Integrations, table =>
            table.HasCheckConstraint("ck_bluecoins_links_kind", "kind IN ('Income', 'Expense', 'Transfer', 'OpeningBalance')"));
        builder.HasKey(link => link.Id);
        builder.Property(link => link.Id).ValueGeneratedNever();
        builder.Property(link => link.Kind).HasConversion<string>().HasMaxLength(16);
        builder.Property(link => link.Fingerprint).HasMaxLength(64).IsFixedLength().IsRequired();

        // A movement of Bluecoins is one operation, however many times its copy comes; and an operation is of one movement.
        builder.HasIndex(link => new { link.WorkspaceId, link.OwnerUserId, link.ExternalId }).IsUnique().HasDatabaseName("ix_bluecoins_links_owner_external_id");
        builder.HasIndex(link => link.OperationId).IsUnique();
    }
}

internal sealed class BluecoinsConnectionConfiguration : IEntityTypeConfiguration<BluecoinsConnection>
{
    public void Configure(EntityTypeBuilder<BluecoinsConnection> builder)
    {
        builder.ToTable("bluecoins_connections", Schemas.Integrations);
        builder.HasKey(connection => connection.Id);
        builder.Property(connection => connection.Id).ValueGeneratedNever();
        builder.Property(connection => connection.FolderId).HasMaxLength(100).IsRequired();
        builder.Property(connection => connection.Code).HasMaxLength(32).IsRequired();
        builder.Property(connection => connection.RequestedMatches).HasConversion<string>().HasMaxLength(16);
        builder.Property(connection => connection.LastCheck).HasConversion<string>().HasMaxLength(32);
        builder.Property(connection => connection.CopyHash).HasMaxLength(64);
        builder.Property(connection => connection.LastWrite).HasConversion<string>().HasMaxLength(16);
        builder.Property<uint>("Version").IsRowVersion();
        builder.HasIndex(connection => new { connection.WorkspaceId, connection.OwnerUserId }).IsUnique().HasDatabaseName("ix_bluecoins_connections_owner");
    }
}

internal sealed class BluecoinsOriginalConfiguration : IEntityTypeConfiguration<BluecoinsOriginal>
{
    public void Configure(EntityTypeBuilder<BluecoinsOriginal> builder)
    {
        builder.ToTable("bluecoins_originals", Schemas.Integrations);
        builder.HasKey(original => original.Id);
        builder.Property(original => original.Id).ValueGeneratedNever();
        builder.HasIndex(original => new { original.WorkspaceId, original.OwnerUserId, original.SavedAt }).HasDatabaseName("ix_bluecoins_originals_owner_saved_at");
    }
}
