# The migrator, the backfill and the application of the Python stack in one image, built in the cluster
# with `minikube -p cad image build`. A real product has an image for the service and one for the migrator,
# each with the files of its own build only.
FROM docker.io/library/python:3.14-slim
RUN pip install --quiet --no-cache-dir --root-user-action=ignore "alembic==1.20.1" "psycopg[binary]==3.3.11" "sqlalchemy==2.1.10"
WORKDIR /app
COPY builds.json migrations.json ./
COPY contract/postgres.sql contract/
COPY python/dbrel.py python/env.py python/tls.py python/names.py python/
COPY python/versions python/versions
ENV DR_ROOT=/app PYTHONDONTWRITEBYTECODE=1 HOME=/tmp
ENTRYPOINT ["python", "/app/python/dbrel.py"]
