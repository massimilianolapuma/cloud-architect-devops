"""note: see migrations.json for its class."""
from alembic import op

revision = "note"
down_revision = "number"


STEPS = """SQL
ALTER TABLE app.item ADD COLUMN note text"""


def upgrade():
    for step in STEPS.removeprefix("SQL\n").split(";\n"):
        op.execute(step)


def downgrade():
    raise RuntimeError("no down in production: correct the schema forward")
