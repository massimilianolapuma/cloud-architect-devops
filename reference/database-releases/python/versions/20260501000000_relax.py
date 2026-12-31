"""relax: see migrations.json for its class."""
from alembic import op

revision = "relax"
down_revision = "merge17"


STEPS = """SQL
ALTER TABLE app.item ALTER COLUMN code DROP NOT NULL;
DROP INDEX app.ux_item_code;
CREATE UNIQUE INDEX ux_item_number ON app.item (number)"""


def upgrade():
    for step in STEPS.removeprefix("SQL\n").split(";\n"):
        op.execute(step)


def downgrade():
    raise RuntimeError("no down in production: correct the schema forward")
