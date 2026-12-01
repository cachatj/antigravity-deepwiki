# Detect docker compose command
DOCKER_COMPOSE := $(shell if docker compose version >/dev/null 2>&1; then echo "docker compose"; else echo "docker-compose"; fi)

.PHONY: all build build-backend build-frontend build-arm build-amd build-backend-arm build-backend-amd up down restart dev dev-backend dev-web logs clean help

all: build up

# Build all Docker images
build: build-frontend
	$(DOCKER_COMPOSE) build

# Build backend service only
build-backend:
	$(DOCKER_COMPOSE) build opendeepwiki

# Build frontend project
build-frontend:
	@echo "Building frontend..."
	cd web && npm install && npm run build

# Build all Docker images for ARM64
build-arm:
	$(DOCKER_COMPOSE) build --build-arg ARCH=arm64

# Build all Docker images for AMD64
build-amd:
	$(DOCKER_COMPOSE) build --build-arg ARCH=amd64

# Build backend service for ARM64
build-backend-arm:
	$(DOCKER_COMPOSE) build --build-arg ARCH=arm64 opendeepwiki

# Build backend service for AMD64
build-backend-amd:
	$(DOCKER_COMPOSE) build --build-arg ARCH=amd64 opendeepwiki

# Start all services in background
up:
	$(DOCKER_COMPOSE) up -d

# Stop all services
down:
	$(DOCKER_COMPOSE) down

# Restart all services
restart: down up

# Start dev environment (foreground with logs)
dev:
	$(DOCKER_COMPOSE) up

# Start backend dev environment only
dev-backend:
	$(DOCKER_COMPOSE) up opendeepwiki

# Start frontend dev environment only
dev-web:
	$(DOCKER_COMPOSE) up web

# Follow service logs
logs:
	$(DOCKER_COMPOSE) logs -f

# Clean all Docker resources (use with caution)
clean:
	$(DOCKER_COMPOSE) down --rmi all --volumes --remove-orphans

# Display help
help:
	@echo "Usage:"
	@echo "  make build              - Build all Docker images"
	@echo "  make build-backend      - Build backend service only"
	@echo "  make build-frontend     - Build frontend project"
	@echo "  make build-arm          - Build all images for ARM64"
	@echo "  make build-amd          - Build all images for AMD64"
	@echo "  make build-backend-arm  - Build backend service for ARM64"
	@echo "  make build-backend-amd  - Build backend service for AMD64"
	@echo "  make up                 - Start all services (detached)"
	@echo "  make down               - Stop all services"
	@echo "  make restart            - Restart all services"
	@echo "  make dev                - Start dev environment (foreground)"
	@echo "  make dev-backend        - Start backend dev environment only"
	@echo "  make dev-web            - Start frontend dev environment only"
	@echo "  make logs               - Follow service logs"
	@echo "  make clean              - Clean all Docker resources (use with caution)"
	@echo "  make help               - Show this help message"

# Default target
default: help
