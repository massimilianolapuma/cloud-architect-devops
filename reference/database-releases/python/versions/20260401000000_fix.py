"""fix: see migrations.json for its class."""
from alembic import op

revision = "fix"
down_revision = "number"


# Outside a transaction, so safe to repeat: an index that a killed run left invalid goes first.
STEPS = """SQL
DROP INDEX CONCURRENTLY IF EXISTS app.ix_item_label;
CREATE INDEX CONCURRENTLY ix_item_label ON app.item (label)"""


def upgrade():
    with op.get_context().autocommit_block():
        for step in STEPS.removeprefix("SQL\n").split(";\n"):
            op.execute(step)


def downgrade():
    raise RuntimeError("no down in production: correct the schema forward")
