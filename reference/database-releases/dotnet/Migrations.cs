using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;

namespace Dbrel;

/// <summary>The migrator's context: no entities, only the migrations of one build, on a connection that is open and has its limits.</summary>
public sealed class MigratorContext(System.Data.Common.DbConnection? connection, bool postgres, IReadOnlySet<string> files) : DbContext
{
    public IReadOnlySet<string> Files => files;

    protected override void OnConfiguring(DbContextOptionsBuilder o)
    {
        // The list is the tool's own table, kept in the schema of the facts.
        if (postgres)
        {
            if (connection is null) { o.UseNpgsql(x => x.MigrationsHistoryTable("applied", "release")); } else { o.UseNpgsql(connection, x => x.MigrationsHistoryTable("applied", "release").CommandTimeout(130)); }
        }
        else
        {
            if (connection is null) { o.UseSqlServer(x => x.MigrationsHistoryTable("applied", "release")); } else { o.UseSqlServer(connection, x => x.MigrationsHistoryTable("applied", "release").CommandTimeout(int.Parse(Env.Get("DR_STATEMENT_SECONDS", "120")))); }
        }
        o.ReplaceService<IMigrationsAssembly, OwnMigrations>();
    }
}

/// <summary>Here one binary holds every build; a real image holds the migrations of its own build and needs no filter.</summary>
public sealed class OwnMigrations(ICurrentDbContext context, IDbContextOptions options, IMigrationsIdGenerator ids, IDiagnosticsLogger<DbLoggerCategory.Migrations> logger)
    : MigrationsAssembly(context, options, ids, logger)
{
    private readonly IReadOnlySet<string> files = ((MigratorContext)context.Context).Files;

    public override IReadOnlyDictionary<string, TypeInfo> Migrations => base.Migrations.Where(m => files.Contains(m.Key)).ToDictionary(m => m.Key, m => m.Value);
}

public abstract class ProductMigration : Migration
{
    protected bool Postgres => ActiveProvider?.Contains("Npgsql", StringComparison.Ordinal) == true;

    /// <summary>In production a schema is corrected forward: no migration here goes down.</summary>
    protected override void Down(MigrationBuilder b) => throw new NotSupportedException("no down in production: correct the schema forward");
}

[DbContext(typeof(MigratorContext)), Migration("20260101000000_init")]
public sealed class Init : ProductMigration
{
    protected override void Up(MigrationBuilder b)
    {
        if (Postgres) { b.EnsureSchema("app"); }
        b.CreateTable("item", schema: "app", columns: t => new
        {
            id = t.Column<long>(nullable: false),
            label = t.Column<string>(maxLength: 200, nullable: true),
            code = t.Column<string>(type: "varchar(8)", nullable: false),
            status = t.Column<string>(type: "varchar(20)", nullable: false, defaultValue: "active"),
        }, constraints: t => t.PrimaryKey("pk_item", x => x.id));
        b.CreateIndex("ux_item_code", "item", "code", schema: "app", unique: true);
    }
}

[DbContext(typeof(MigratorContext)), Migration("20260201000000_number")]
public sealed class Number : ProductMigration
{
    protected override void Up(MigrationBuilder b) => b.AddColumn<long>("number", "item", schema: "app", nullable: true);
}

[DbContext(typeof(MigratorContext)), Migration("20260301000000_note")]
public sealed class Note : ProductMigration
{
    protected override void Up(MigrationBuilder b) => b.AddColumn<string>("note", "item", schema: "app", maxLength: 200, nullable: true);
}

/// <summary>Of 1.6.2 first. On the model of 1.7 it was added again and got this identifier back by hand (SR-D5).</summary>
[DbContext(typeof(MigratorContext)), Migration("20260401000000_fix")]
public sealed class Fix : ProductMigration
{
    protected override void Up(MigrationBuilder b)
    {
        var index = b.CreateIndex("ix_item_label", "item", "label", schema: "app");
        if (!Postgres) { return; }
        // Outside a transaction, so safe to repeat: an index that a killed run left invalid goes first.
        index.Annotation("Npgsql:CreatedConcurrently", true);
        b.Operations.Clear();
        b.Sql("DROP INDEX CONCURRENTLY IF EXISTS app.ix_item_label", suppressTransaction: true);
        b.CreateIndex("ix_item_label", "item", "label", schema: "app").Annotation("Npgsql:CreatedConcurrently", true);
    }
}

[DbContext(typeof(MigratorContext)), Migration("20260501000000_relax")]
public sealed class Relax : ProductMigration
{
    protected override void Up(MigrationBuilder b)
    {
        b.DropIndex("ux_item_code", schema: "app", table: "item");
        b.AlterColumn<string>("code", "item", type: "varchar(8)", schema: "app", nullable: true, oldClrType: typeof(string), oldType: "varchar(8)", oldNullable: false);
        b.CreateIndex("ux_item_number", "item", "number", schema: "app", unique: true, filter: Postgres ? null : "[number] IS NOT NULL");
    }
}

[DbContext(typeof(MigratorContext)), Migration("20260601000000_remove")]
public sealed class Remove : ProductMigration
{
    protected override void Up(MigrationBuilder b) => b.DropColumn("code", "item", schema: "app");
}
