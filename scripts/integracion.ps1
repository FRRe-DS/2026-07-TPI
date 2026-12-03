<#
.SYNOPSIS
  Levanta M8 como "puente" de integración: RabbitMQ, Keycloak y la API de M8
  compartidos con los otros grupos por Tailscale.

.DESCRIPTION
  1. Toma la IP de Tailscale de esta máquina (o la que se pase con -Ip).
  2. Descarga el realm ds-2026-realm de la cátedra si todavía no está.
  3. Levanta docker-compose.yml + docker-compose.integracion.yml.
  4. Crea en RabbitMQ el usuario "integracion" para los otros grupos: puede
     publicar y declarar sus propios exchanges y colas, pero no tocar las de M8 (m8.*).
  5. Muestra los datos para pasarles a los demás grupos.

  Requiere en .env: RABBITMQ_USER, RABBITMQ_PASSWORD, KEYCLOAK_ADMIN_PASSWORD
  y RABBITMQ_INTEGRACION_PASSWORD (ver .env.example).

.EXAMPLE
  .\scripts\integracion.ps1
  .\scripts\integracion.ps1 -Ip 192.168.0.50    # sin Tailscale, misma red
  .\scripts\integracion.ps1 -Bajar
#>
param(
    [string]$Ip,
    [switch]$Bajar
)

$ErrorActionPreference = 'Stop'
$raiz = Split-Path -Parent $PSScriptRoot
Set-Location $raiz
$compose = @('-f', 'docker-compose.yml', '-f', 'docker-compose.integracion.yml')

function Read-EnvFile {
    $valores = @{}
    if (-not (Test-Path '.env')) { throw "Falta el archivo .env (copiar .env.example)." }
    foreach ($linea in Get-Content '.env') {
        if ($linea -match '^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.*)\s*$') { $valores[$Matches[1]] = $Matches[2] }
    }
    return $valores
}

function Get-TailscaleIp {
    $exe = (Get-Command tailscale -ErrorAction SilentlyContinue).Source
    if (-not $exe) {
        $exe = 'C:\Program Files\Tailscale\tailscale.exe'
        if (-not (Test-Path $exe)) { throw "No encuentro Tailscale. Instalarlo (https://tailscale.com/download) o pasar -Ip." }
    }
    $salida = & $exe ip -4
    if ($LASTEXITCODE -ne 0 -or -not $salida) { throw "Tailscale no está conectado (correr 'tailscale up')." }
    return ($salida | Select-Object -First 1).Trim()
}

if ($Bajar) {
    if (-not $Ip) { $Ip = '127.0.0.1' }  # TS_IP es obligatoria para el compose, aunque al bajar no importa
    $env:TS_IP = $Ip
    docker compose @compose down
    exit $LASTEXITCODE
}

$envs = Read-EnvFile
foreach ($clave in 'RABBITMQ_USER', 'RABBITMQ_PASSWORD', 'KEYCLOAK_ADMIN_PASSWORD', 'RABBITMQ_INTEGRACION_PASSWORD') {
    if (-not $envs[$clave]) { throw "Falta $clave en .env." }
}

if (-not $Ip) { $Ip = Get-TailscaleIp }
$env:TS_IP = $Ip
Write-Host "IP compartida: $Ip"

# El Keycloak de la cátedra (si está corriendo aparte) usa el mismo puerto.
$ocupado = docker ps --filter 'publish=8080' --format '{{.Names}}' | Where-Object { $_ -ne 'm8-keycloak' }
if ($ocupado) { throw "El puerto 8080 lo usa '$ocupado' (¿el Keycloak de la cátedra?). Bajarlo primero." }

$realm = Join-Path $raiz 'integracion\keycloak\realm-config\ds-2026-realm.json'
if (-not (Test-Path $realm)) {
    New-Item -ItemType Directory -Force (Split-Path $realm) | Out-Null
    Write-Host "Descargando el realm de la cátedra..."
    Invoke-WebRequest -UseBasicParsing -OutFile $realm `
        -Uri 'https://raw.githubusercontent.com/FRRe-DS/2026-TPI/main/keycloak/realm-config/ds-2026-realm.json'
}

docker compose @compose up -d --build --wait
if ($LASTEXITCODE -ne 0) { throw "docker compose up falló." }

# Usuario para los otros grupos. configure/read excluyen m8.* para que nadie borre ni consuma la cola de M8.
$pass = $envs['RABBITMQ_INTEGRACION_PASSWORD']
$existe = [bool](docker exec m8-rabbitmq rabbitmqctl list_users --silent | Select-String '^integracion\s')
if ($existe) {
    docker exec m8-rabbitmq rabbitmqctl change_password integracion $pass | Out-Null
} else {
    docker exec m8-rabbitmq rabbitmqctl add_user integracion $pass | Out-Null
}
docker exec m8-rabbitmq rabbitmqctl set_permissions -p / integracion '^(?!m8\.).*' '.*' '^(?!m8\.).*' | Out-Null
if ($LASTEXITCODE -ne 0) { throw "No se pudieron dar permisos al usuario integracion en RabbitMQ." }

Write-Host ""
Write-Host "Listo. Datos para los otros grupos (la contraseña de RabbitMQ pasarla por privado):"
Write-Host "  RabbitMQ  amqp://integracion:<contraseña>@${Ip}:5672/   (vhost /)"
Write-Host "            M6 -> exchange m6.events (topic, durable), routing keys trip.*"
Write-Host "            M5/M7/M9 -> exchange movilidad.eventos (topic, durable)"
Write-Host "  Keycloak  http://${Ip}:8080/realms/ds-2026-realm   (token: .../protocol/openid-connect/token)"
Write-Host "            Emisor (iss) de los tokens: http://${Ip}:8080/realms/ds-2026-realm"
Write-Host "  API M8    http://${Ip}:8088   (Swagger en la raíz)"
