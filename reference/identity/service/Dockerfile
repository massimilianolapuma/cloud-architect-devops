# The sample of reference/identity (modes service, validator, echo), built in the cluster with
# `minikube -p cad image build`. Node runs the TypeScript sources directly (type stripping).
FROM node:26.15.1-alpine3.25
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --omit=dev --no-audit --no-fund
COPY src/ src/
USER 1000
EXPOSE 8080
CMD ["node", "src/main.ts"]
