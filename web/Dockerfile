# syntax=docker/dockerfile:1

# Build argument for custom CA certificates directory (relative to build context)
ARG CUSTOM_CERT_DIR="certs"

# Dependency installation stage
FROM node:20-slim AS deps
WORKDIR /app

# Install dependencies
COPY package.json package-lock.json* ./
RUN npm ci

# Build stage
FROM node:20-slim AS builder
WORKDIR /app

COPY --from=deps /app/node_modules ./node_modules
COPY . .

# API_PROXY_URL is not needed at build time, it is provided at runtime via environment variables
ENV NEXT_TELEMETRY_DISABLED=1
RUN npm run build

# Production runtime stage
FROM node:20-slim AS runner
WORKDIR /app

ENV NODE_ENV=production

# Install ca-certificates and any custom CA certs (.crt or .pem) from CUSTOM_CERT_DIR in the build context
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates && rm -rf /var/lib/apt/lists/*
ARG CUSTOM_CERT_DIR
RUN --mount=type=bind,target=/tmp/build-context \
    CERT_SRC="/tmp/build-context/${CUSTOM_CERT_DIR}"; \
    if [ -n "${CUSTOM_CERT_DIR}" ] && [ -d "${CERT_SRC}" ]; then \
        mkdir -p /usr/local/share/ca-certificates/custom && \
        find "${CERT_SRC}" -type f \( -name '*.crt' -o -name '*.pem' \) | while IFS= read -r cert; do \
            name=$(basename "${cert}"); \
            cp "${cert}" "/usr/local/share/ca-certificates/custom/${name%.*}.crt"; \
        done && \
        update-ca-certificates; \
    else \
        echo "No custom certificates found in '${CUSTOM_CERT_DIR}', skipping."; \
    fi

# Ensure Node.js trusts system CA bundle (including any installed custom CA certificates)
ENV NODE_EXTRA_CA_CERTS=/etc/ssl/certs/ca-certificates.crt

# Create non-root user
RUN addgroup --system --gid 1001 nodejs
RUN adduser --system --uid 1001 nextjs

# Copy build artifacts
COPY --from=builder /app/public ./public
COPY --from=builder --chown=nextjs:nodejs /app/.next/standalone ./
COPY --from=builder --chown=nextjs:nodejs /app/.next/static ./.next/static

# Do not copy .env file — API_PROXY_URL is provided at runtime via environment variables

USER nextjs

EXPOSE 3000

ENV PORT=3000
ENV HOSTNAME="0.0.0.0"

CMD ["node", "server.js"]
