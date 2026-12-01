# antigravity-deepwiki

Helm chart for deploying **Antigravity DeepWiki** on Kubernetes:
- **Backend API (`opendeepwiki`)**: .NET 10 ASP.NET Core Minimal API on port `8080`, backed by a `/data` PersistentVolumeClaim (SQLite database + cloned Git repositories, or PostgreSQL via `config.DB_TYPE=postgresql`).
- **Frontend (`web`)**: Next.js 16 standalone UI on port `3000`, forwarding `/api/*` requests to the backend via `API_PROXY_URL`.

## Prerequisites

- Kubernetes `>= 1.25.0`
- Helm `>= 3.12`
- Container images built locally or pushed to your registry from:
  - `src/OpenDeepWiki/Dockerfile` (`api.image.repository`)
  - `web/Dockerfile` (`web.image.repository`)

### Building Images (with Optional Custom CA Certificates)

Both Dockerfiles accept `ARG CUSTOM_CERT_DIR="certs"` to install corporate or self-signed `.crt`/`.pem` CA certificates via `update-ca-certificates` (skipped automatically when the directory does not exist):

```bash
# Backend API image
docker build -f src/OpenDeepWiki/Dockerfile \
  --build-arg CUSTOM_CERT_DIR=certs \
  -t antigravity-deepwiki/opendeepwiki:1.0.0 .

# Frontend Web image
docker build -f web/Dockerfile \
  --build-arg CUSTOM_CERT_DIR=certs \
  -t antigravity-deepwiki/web:1.0.0 ./web
```

## Quick Start

1. Create a Kubernetes Secret with your JWT secret and LLM API keys:

```bash
kubectl create namespace deepwiki
kubectl -n deepwiki create secret generic deepwiki-secrets \
  --from-literal=JWT_SECRET_KEY="$(openssl rand -base64 48)" \
  --from-literal=CHAT_API_KEY="sk-ant-..." \
  --from-literal=WIKI_CATALOG_API_KEY="AIza..." \
  --from-literal=WIKI_CONTENT_API_KEY="AIza..."
```

2. Install the chart:

```bash
helm upgrade --install deepwiki ./charts/antigravity-deepwiki \
  --namespace deepwiki \
  --set secret.existingSecret=deepwiki-secrets
```

3. Verify the release:

```bash
helm -n deepwiki test deepwiki
kubectl -n deepwiki port-forward svc/deepwiki-antigravity-deepwiki-web 3000:3000
```

Open `http://localhost:3000`.

## Using LM Studio

To point the API at a local or in-cluster LM Studio server:

```bash
helm upgrade --install deepwiki ./charts/antigravity-deepwiki \
  --namespace deepwiki \
  --set secret.existingSecret=deepwiki-secrets \
  --set lmStudio.enabled=true \
  --set lmStudio.endpoint="http://lmstudio.ai.svc.cluster.local:1234/v1" \
  --set lmStudio.model="qwen2.5-coder-32b-instruct"
```

When `lmStudio.enabled=true`, the chart populates `ENDPOINT`, `CHAT_REQUEST_TYPE=LMStudio`, `WIKI_CATALOG_ENDPOINT`, `WIKI_CATALOG_REQUEST_TYPE=LMStudio`, `WIKI_CONTENT_ENDPOINT`, and `WIKI_CONTENT_REQUEST_TYPE=LMStudio` (plus `WIKI_CATALOG_MODEL` and `WIKI_CONTENT_MODEL` if `lmStudio.model` is set). Any explicit key under `config` overrides these defaults.

## Exposing the Application

### Ingress (`networking.k8s.io/v1`)

```yaml
ingress:
  enabled: true
  className: nginx
  hosts:
    - host: deepwiki.example.com
      paths:
        - path: /
          pathType: Prefix
  tls:
    - secretName: deepwiki-tls
      hosts:
        - deepwiki.example.com
```

### Gateway API (`gateway.networking.k8s.io/v1`)

```yaml
httpRoute:
  enabled: true
  parentRefs:
    - name: gateway
      namespace: gateway-system
      sectionName: https
  hostnames:
    - deepwiki.example.com
```

If you need direct routing to the API Service without going through the Next.js proxy, set `ingress.apiPaths` / `httpRoute.apiPaths` (e.g. `["/api/v1"]`) or configure `httpRoute.api.parentRefs` for a dedicated API HTTPRoute.

## Key Values

| Key | Description | Default |
|-----|-------------|---------|
| `api.replicaCount` | API pod replicas (keep `1` for SQLite + RWO PVC) | `1` |
| `api.image.repository` | Backend API image repository | `antigravity-deepwiki/opendeepwiki` |
| `api.service.port` | Backend API Service port | `8080` |
| `web.replicaCount` | Stateless Next.js frontend replicas | `1` |
| `web.image.repository` | Frontend Web image repository | `antigravity-deepwiki/web` |
| `web.service.port` | Frontend Web Service port | `3000` |
| `web.apiProxyUrl` | Override `API_PROXY_URL` (defaults to in-cluster API Service) | `""` |
| `persistence.enabled` | Mount a PVC at `/data` in the API container | `true` |
| `persistence.size` | PersistentVolumeClaim size | `10Gi` |
| `secret.existingSecret` | Existing Secret name for API keys and `JWT_SECRET_KEY` | `""` |
| `secret.values` | Inline secret key/value pairs (for local/dev testing only) | `{}` |
| `lmStudio.enabled` | Enable LM Studio defaults in the API ConfigMap | `false` |
| `lmStudio.endpoint` | LM Studio OpenAI-compatible base URL | `http://host.docker.internal:1234/v1` |
| `lmStudio.model` | Optional default model name for LM Studio | `""` |
| `config` | Non-secret environment variables for the API ConfigMap | See `values.yaml` |
| `ingress.enabled` | Create an Ingress resource | `false` |
| `httpRoute.enabled` | Create a Gateway API HTTPRoute resource | `false` |
