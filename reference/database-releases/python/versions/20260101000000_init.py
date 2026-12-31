"""init: see migrations.json for its class."""
from alembic import op

revision = "init"
down_revision = None


STEPS = """SQL
CREATE SCHEMA app;
CREATE TABLE app.item (id bigint PRIMARY KEY, label text, code varchar(8) NOT NULL, status text NOT NULL DEFAULT 'active');
CREATE UNIQUE INDEX ux_item_code ON app.item (code)"""


def upgrade():
    for step in STEPS.removeprefix("SQL\n").split(";\n"):
        op.execute(step)


def downgrade():
    raise RuntimeError("no down in production: correct the schema forward")
