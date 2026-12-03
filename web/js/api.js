// Acceso a la API de M8 y a los tokens de la demo.
//
// - El token se pide a /auth/<perfil>: nginx agrega el secreto del client, así
//   el navegador nunca lo ve. Vence a los 5 minutos y se renueva solo.
// - Los errores llegan como application/problem+json y se convierten en ErrorApi,
//   con un mensaje listo para mostrar.
// - Las operaciones que crean algo mandan Idempotency-Key. Quien llama genera la
//   clave una vez por acción del usuario: si reintenta (por un corte o un timeout),
//   reusa la misma clave y M8 no duplica el efecto (RNF-09, recuperación en RNF-15).

const TIEMPO_MAXIMO_MS = 15000;

export const PERFILES = {
  cliente: { nombre: 'Pasajero', rol: 'CLIENTE', emoji: '🧍' },
  conductor: { nombre: 'Conductor', rol: 'CONDUCTOR', emoji: '🚗' },
  operador: { nombre: 'Operador', rol: 'OPERADOR', emoji: '🎧' },
};

let sesion = null; // { perfil, token, vence, sub }
const otros = {}; // tokens que no son de la sesión (el de servicio del simulador)

export class ErrorApi extends Error {
  constructor(estado, titulo, detalle) {
    super(detalle || titulo);
    this.estado = estado;
    this.titulo = titulo;
    this.detalle = detalle;
  }
  get esConexion() { return this.estado === 0; }
}

export function uuid() {
  const b = crypto.getRandomValues(new Uint8Array(16));
  b[6] = (b[6] & 0x0f) | 0x40;
  b[8] = (b[8] & 0x3f) | 0x80;
  const h = [...b].map((x) => x.toString(16).padStart(2, '0')).join('');
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

function leerToken(token) {
  const parte = token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/');
  const json = decodeURIComponent(
    atob(parte.padEnd(parte.length + ((4 - (parte.length % 4)) % 4), '='))
      .split('')
      .map((c) => '%' + c.charCodeAt(0).toString(16).padStart(2, '0'))
      .join(''),
  );
  return JSON.parse(json);
}

async function conTiempo(url, opciones) {
  const control = new AbortController();
  const reloj = setTimeout(() => control.abort(), TIEMPO_MAXIMO_MS);
  try {
    return await fetch(url, { ...opciones, signal: control.signal });
  } catch (e) {
    if (e.name === 'AbortError') {
      throw new ErrorApi(0, 'El servidor tardó demasiado', 'No hubo respuesta a tiempo. Podés reintentar.');
    }
    throw new ErrorApi(0, 'Sin conexión', 'No se pudo contactar al servidor. Revisá que M8 esté levantado y reintentá.');
  } finally {
    clearTimeout(reloj);
  }
}

/** Pide un token para el perfil y lo deja como sesión actual. */
export async function entrar(perfil) {
  const r = await conTiempo(`/auth/${perfil}`, { method: 'POST' });
  if (!r.ok) {
    throw new ErrorApi(r.status, 'No se pudo iniciar sesión',
      r.status === 401 || r.status === 400
        ? 'Keycloak rechazó las credenciales del perfil. Revisá los secretos en el .env.'
        : 'Keycloak no respondió. Revisá que el Keycloak de la cátedra esté levantado en el puerto 8080.');
  }
  const datos = await r.json();
  const payload = leerToken(datos.access_token);
  sesion = {
    perfil,
    token: datos.access_token,
    vence: Date.now() + (datos.expires_in - 20) * 1000,
    sub: payload.sub,
  };
  sessionStorage.setItem('m8.perfil', perfil);
  return sesion;
}

export function salir() {
  sesion = null;
  sessionStorage.removeItem('m8.perfil');
}

export function sesionActual() { return sesion; }

/** Id (sub) del perfil, sin cambiar la sesión actual. Lo usa el simulador del operador. */
export async function idDePerfil(perfil) {
  const r = await conTiempo(`/auth/${perfil}`, { method: 'POST' });
  if (!r.ok) throw new ErrorApi(r.status, 'No se pudo obtener el id del perfil', null);
  return leerToken((await r.json()).access_token).sub;
}

/** Token de otro perfil (por ejemplo "servicio"), sin cambiar la sesión. Se renueva solo. */
async function tokenDe(perfil) {
  const t = otros[perfil];
  if (t && Date.now() < t.vence) return t.token;
  const r = await conTiempo(`/auth/${perfil}`, { method: 'POST' });
  if (!r.ok) throw new ErrorApi(r.status, `No se pudo obtener el token de ${perfil}`, 'Revisá la configuración de Keycloak en el .env.');
  const datos = await r.json();
  otros[perfil] = { token: datos.access_token, vence: Date.now() + (datos.expires_in - 20) * 1000 };
  return datos.access_token;
}

async function tokenVigente() {
  if (!sesion) throw new ErrorApi(401, 'Sesión cerrada', 'Volvé a elegir un perfil.');
  if (Date.now() > sesion.vence) await entrar(sesion.perfil);
  return sesion.token;
}

function mensajePorEstado(estado) {
  return {
    400: 'Hay datos inválidos.',
    401: 'La sesión venció.',
    403: 'Tu perfil no tiene permiso para esta operación.',
    404: 'No se encontró lo que buscabas.',
    409: 'La operación no se pudo hacer en el estado actual.',
    422: 'La operación fue rechazada.',
    429: 'Demasiados pedidos seguidos. Esperá unos segundos.',
    503: 'El servicio no está disponible por el momento.',
  }[estado] || 'Ocurrió un error inesperado en el servidor.';
}

async function errorDesde(r) {
  let titulo = mensajePorEstado(r.status);
  let detalle = null;
  try {
    const p = await r.json();
    if (p.title) titulo = p.title;
    if (p.detail) detalle = p.detail;
    if (p.errors) {
      detalle = Object.values(p.errors).flat().join(' ');
    }
  } catch { /* sin cuerpo */ }
  if (r.status === 403 && !detalle) detalle = mensajePorEstado(403);
  return new ErrorApi(r.status, titulo, detalle);
}

/**
 * Llama a la API de M8.
 * @param {string} metodo GET, POST, PATCH
 * @param {string} ruta  por ejemplo /api/v1/tickets
 * @param {{cuerpo?: any, clave?: string, binario?: boolean, consulta?: object, como?: string}} op
 *   como: llamar con el token de otro perfil (el simulador usa "servicio").
 */
export async function api(metodo, ruta, op = {}) {
  let url = ruta;
  if (op.consulta) {
    const q = new URLSearchParams();
    for (const [k, v] of Object.entries(op.consulta)) {
      if (v !== undefined && v !== null && v !== '') q.set(k, v);
    }
    if ([...q].length) url += `?${q}`;
  }

  const enviar = async () => {
    const token = op.como ? await tokenDe(op.como) : await tokenVigente();
    const encabezados = { Authorization: `Bearer ${token}` };
    if (op.cuerpo !== undefined) encabezados['Content-Type'] = 'application/json';
    if (op.clave) encabezados['Idempotency-Key'] = op.clave;
    return conTiempo(url, {
      method: metodo,
      headers: encabezados,
      body: op.cuerpo !== undefined ? JSON.stringify(op.cuerpo) : undefined,
    });
  };

  let r = await enviar();
  if (r.status === 401 && sesion && !op.como) {
    // Token vencido o revocado: renovar una vez y repetir.
    await entrar(sesion.perfil);
    r = await enviar();
  }
  if (!r.ok) throw await errorDesde(r);
  if (op.binario) return r.blob();
  if (r.status === 204) return null;
  const texto = await r.text();
  return texto ? JSON.parse(texto) : null;
}
