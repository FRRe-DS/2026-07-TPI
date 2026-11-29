FROM otel/opentelemetry-collector:0.148.0 AS upstream

FROM alpine:3.23
RUN apk add --no-cache ca-certificates docker-cli python3
COPY --from=upstream /otelcol /usr/local/bin/otelcol
WORKDIR /opt/m8
COPY collector.py sampler.py ./
ENTRYPOINT ["python3", "-B", "collector.py"]
