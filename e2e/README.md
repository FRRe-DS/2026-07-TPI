# Pruebas E2E de M8

Ejecutan M8 desde su Dockerfile con PostgreSQL, Redis, RabbitMQ y Mailpit. El runner genera un JWT de prueba con una clave RSA efímera en memoria; M8 valida la firma mediante OIDC como en una instalación habitual. El stack no publica puertos ni usa otros módulos, correo externo o el archivo de entorno de desarrollo.

## Ejecutar localmente

Desde la raíz del repositorio y con Docker Compose y el motor de Docker activos:

```sh
docker compose --project-name m8-e2e-local --env-file e2e/compose.env -f e2e/docker-compose.yml up --build --abort-on-container-exit --exit-code-from e2e
docker compose --project-name m8-e2e-local --env-file e2e/compose.env -f e2e/docker-compose.yml down --volumes
```

Ejecutar el segundo comando aunque falle la suite. Usar un nombre de proyecto distinto para ejecuciones concurrentes; si quedó una ejecución interrumpida, limpiar ese proyecto antes de repetir. La suite usa identificadores nuevos y los únicos datos requeridos son los que crea la propia prueba.

- **QR:** exige HTTP 201 al emitir, 200 al validar y 409 con `/errores/qr-usado` al enviar otra vez exactamente el mismo token y viaje.
- **Notificación:** publica dos veces el mismo evento, comprueba dos ACK y una cola de errores vacía. Verifica una sola notificación `ENVIADA` con un intento `EXITO`, y un solo correo al destinatario esperado, unido al envío por `X-M8-Notificacion-Id`.

## Verificar regresiones controladas

En una copia de trabajo descartable, ejecutar la suite sin cambios y guardar el resultado. En una ejecución aparte, permitir temporalmente la segunda validación del mismo QR; debe fallar únicamente el escenario de QR por no obtener 409. Luego, desde una copia limpia, forzar temporalmente un segundo envío SMTP exitoso para la misma notificación de asignación; debe fallar el escenario de notificación por encontrar dos correos. Limpiar el stack entre ejecuciones, descartar ambos cambios temporales y repetir la suite original. Adjuntar las cuatro salidas como evidencia de verificación; no incluir esos cambios en el PR.
