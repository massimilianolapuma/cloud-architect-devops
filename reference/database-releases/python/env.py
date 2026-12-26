"""Alembic's environment. The migrator hands over its connection, with the limits already committed."""
from alembic import context

cfg = context.config


def record(ctx, step, heads, run_args):
    # The database's own list, in the migration's transaction: Alembic's table holds a position only.
    for rev in step.up_revision_ids:
        if rev in cfg.attributes["ids"]:
            ctx.connection.exec_driver_sql("INSERT INTO release.applied (id) VALUES (%s) ON CONFLICT DO NOTHING", (rev,))


context.configure(connection=cfg.attributes["connection"], target_metadata=None, transaction_per_migration=True, on_version_apply=record, version_table_schema="release")
with context.begin_transaction():
    context.run_migrations()
