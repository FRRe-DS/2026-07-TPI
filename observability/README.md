# Observabilidad de M8 en Grafana Cloud

El [Compose de observabilidad](compose.yml) levanta un solo servicio: el Collector. Recibe trazas, métricas y logs por OTLP y agrega las métricas de los contenedores del proyecto M8. No levanta Grafana, Loki, Tempo ni Prometheus locales.

## Levantar desde la raíz del repositorio

1. Exportá las cuatro variables con los valores de **Grafana Cloud → OpenTelemetry**:

   ```sh
   export OTEL_SERVICE_NAME='m8-docker'
   export OTEL_EXPORTER_OTLP_ENDPOINT='https://otlp-gateway-<región>.grafana.net/otlp'
   export OTEL_EXPORTER_OTLP_PROTOCOL='http/protobuf'
   export OTEL_EXPORTER_OTLP_HEADERS='Authorization=Basic%20<valor-de-Grafana-Cloud>'
   ```

   Usá el encabezado tal como lo entrega Grafana Cloud. No guardes el token en el repositorio ni compartas la salida de `docker compose config` con los valores reales.

2. Si todavía tenés LGTM levantado, detené únicamente ese contenedor antes de arrancar el Collector: comparten los puertos OTLP. Podés identificarlo con `docker ps --filter label=com.docker.compose.service=lgtm`. Después arrancá el Collector en su proyecto reservado:

   ```sh
   docker compose -p m8-observability -f observability/compose.yml up -d --build
   ```

3. Para enviar también las señales de la API, usá el archivo adicional del Compose principal:

   ```sh
   docker compose -f docker-compose.yml -f observability/app.compose.yml up -d
   ```

   La API manda por gRPC al Collector en `http://collector:4317`, no a Cloud. El Compose principal por sí solo mantiene la observabilidad desactivada por defecto.

## Qué buscar en Grafana Cloud

- **API:** buscá el servicio `m8-api`; sus trazas, métricas y logs conservan ese nombre.
- **Docker:** buscá las métricas `m8.container.*` bajo el servicio que pusiste en `OTEL_SERVICE_NAME`. Incluyen CPU, RAM, bytes de red, bytes leídos/escritos en disco y tamaño de la capa escribible del contenedor. El tamaño no incluye volúmenes ni bind mounts.
- El muestreador solo consulta el proyecto Compose `2026-07-tpi` por defecto. Si levantás la aplicación desde una carpeta con otro nombre o con `-p` o `COMPOSE_PROJECT_NAME`, exportá `M8_METRICS_COMPOSE_PROJECT` con ese nombre antes de levantar el Collector.

Los puertos OTLP publicados son `127.0.0.1:4317` y `127.0.0.1:4318`. El muestreador necesita acceso al socket local de Docker: incluso montado con `:ro`, es un acceso privilegiado al daemon. Usá este Compose solo en un host de confianza. Si el muestreador recibe `permission denied` en un host con SELinux, el administrador debe habilitar el acceso al socket bajo la política del host. Hasta entonces no habrá métricas Docker; la recepción OTLP no depende del socket.
