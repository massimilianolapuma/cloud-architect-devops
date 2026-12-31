"""Joins the line of 1.6 patches with 1.7. No statement of its own, so it is not in the list."""
revision = "merge17"
down_revision = ("note", "fix")


def upgrade():
    pass


def downgrade():
    raise RuntimeError("no down in production: correct the schema forward")
