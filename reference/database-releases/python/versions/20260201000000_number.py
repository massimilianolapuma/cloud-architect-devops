"""number: see migrations.json for its class."""
from alembic import op

revision = "number"
down_revision = "init"


STEPS = """SQL
ALTER TABLE app.item ADD COLUMN number bigint"""


def upgrade():
    for step in STEPS.removeprefix("SQL\n").split(";\n"):
        op.execute(step)


def downgrade():
    raise RuntimeError("no down in production: correct the schema forward")
