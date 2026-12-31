"""remove: see migrations.json for its class."""
from alembic import op

revision = "remove"
down_revision = "relax"


STEPS = """SQL
ALTER TABLE app.item DROP COLUMN code"""


def upgrade():
    for step in STEPS.removeprefix("SQL\n").split(";\n"):
        op.execute(step)


def downgrade():
    raise RuntimeError("no down in production: correct the schema forward")
