# Interfaz web de M8: archivos estáticos servidos por nginx (sin paso de build).
FROM nginx:1.27-alpine

# Solo reemplazar estas variables en la plantilla (no las propias de nginx, como $uri).
ENV NGINX_ENVSUBST_FILTER="^(KEYCLOAK_|UI_)"

COPY nginx/default.conf.template /etc/nginx/templates/default.conf.template
COPY index.html /usr/share/nginx/html/index.html
COPY css /usr/share/nginx/html/css
COPY js /usr/share/nginx/html/js

EXPOSE 80
