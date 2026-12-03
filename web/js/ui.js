// Piezas de interfaz reutilizables. Todo el texto entra con textContent (nunca
// innerHTML con datos), así nada de lo que venga de la API se interpreta como HTML.

/** Crea un elemento: h('div', { class: 'x', onclick: fn }, 'texto', otroNodo) */
export function h(etiqueta, atributos = {}, ...hijos) {
  const el = document.createElement(etiqueta);
  for (const [k, v] of Object.entries(atributos || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'class') el.className = v;
    else if (k === 'value') el.value = v;
    else if (v === true) el.setAttribute(k, '');
    else el.setAttribute(k, v);
  }
  agregar(el, hijos);
  return el;
}

function agregar(el, hijos) {
  for (const hijo of hijos.flat()) {
    if (hijo === undefined || hijo === null || hijo === false) continue;
    el.append(hijo instanceof Node ? hijo : document.createTextNode(String(hijo)));
  }
}

export function vaciar(el, ...hijos) {
  el.replaceChildren();
  agregar(el, hijos);
  return el;
}

// ---------- Estados (RNF-15): espera, vacío, error con recuperación ----------

export function cargando(texto = 'Cargando…') {
  return h('div', { class: 'estado-carga' }, h('div', { class: 'girador' }), texto);
}

export function esqueleto(filas = 3) {
  return h('div', {}, ...Array.from({ length: filas }, () => h('div', { class: 'esqueleto' })));
}

export function vacio(icono, texto, accion) {
  return h('div', { class: 'estado-vacio' },
    h('div', { class: 'grande' }, icono), h('div', {}, texto),
    accion ? h('div', { class: 'arriba' }, accion) : null);
}

export function errorConReintento(error, reintentar) {
  return h('div', { class: 'estado-error' },
    h('div', { class: 'grande' }, error.esConexion ? '📡' : '⚠️'),
    h('strong', {}, error.titulo || 'Algo salió mal'),
    error.detalle ? h('p', {}, error.detalle) : h('p', {}, ' '),
    reintentar ? h('button', { class: 'boton secundario', onclick: reintentar }, '↻ Reintentar') : null);
}

/**
 * Carga datos en un contenedor mostrando espera, error con reintento o el resultado.
 * @param {HTMLElement} contenedor
 * @param {() => Promise<any>} pedir
 * @param {(datos:any) => Node} dibujar
 */
export async function cargarEn(contenedor, pedir, dibujar, { filas = 3 } = {}) {
  vaciar(contenedor, esqueleto(filas));
  try {
    const datos = await pedir();
    vaciar(contenedor, dibujar(datos));
  } catch (e) {
    vaciar(contenedor, errorConReintento(e, () => cargarEn(contenedor, pedir, dibujar, { filas })));
  }
}

/** Ejecuta una acción de un botón: lo deshabilita y muestra el girador mientras espera. */
export async function conBoton(boton, accion) {
  const original = [...boton.childNodes];
  boton.disabled = true;
  vaciar(boton, h('span', { class: 'girador' }), 'Procesando…');
  try {
    return await accion();
  } finally {
    boton.disabled = false;
    vaciar(boton, ...original);
  }
}

// ---------- Mensajes flotantes ----------

const tostadas = () => document.getElementById('tostadas');

export function avisar(texto, tipo = 'ok', ms = 3800) {
  const t = h('div', { class: `tostada ${tipo}`, role: 'status' },
    h('span', {}, tipo === 'error' ? '✕' : tipo === 'ok' ? '✓' : 'ℹ'), h('span', {}, texto));
  tostadas().append(t);
  setTimeout(() => t.remove(), ms);
}

export function avisarError(e) {
  avisar(e.detalle ? `${e.titulo}: ${e.detalle}` : e.titulo || String(e), 'error', 6000);
}

// ---------- Ventana modal (con Cancelar) ----------

/**
 * Abre un modal. `contenido` recibe { cerrar } y devuelve el cuerpo.
 * Cierra con Escape, con el velo o con Cancelar (estado de cancelación de RNF-15).
 */
export function modal(titulo, contenido) {
  const velo = h('div', { class: 'velo' });
  const cerrar = () => { velo.remove(); document.removeEventListener('keydown', escape); };
  const escape = (e) => { if (e.key === 'Escape') cerrar(); };
  velo.addEventListener('click', (e) => { if (e.target === velo) cerrar(); });
  document.addEventListener('keydown', escape);
  velo.append(h('div', { class: 'modal', role: 'dialog', 'aria-modal': 'true' },
    h('h2', {}, titulo), contenido({ cerrar })));
  document.body.append(velo);
  return cerrar;
}

/** Pide confirmación antes de una acción que cambia algo. */
export function confirmar(titulo, texto, etiqueta = 'Confirmar') {
  return new Promise((resolver) => {
    modal(titulo, ({ cerrar }) => h('div', {},
      h('p', { class: 'tenue' }, texto),
      h('div', { class: 'pie' },
        h('button', { class: 'boton borde', onclick: () => { cerrar(); resolver(false); } }, 'Cancelar'),
        h('button', { class: 'boton', onclick: () => { cerrar(); resolver(true); } }, etiqueta))));
  });
}

// ---------- Formato ----------

export function fecha(iso) {
  if (!iso) return '—';
  return new Date(iso).toLocaleString('es-AR', { dateStyle: 'short', timeStyle: 'short' });
}

export function hace(iso) {
  const s = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 60) return 'hace instantes';
  if (s < 3600) return `hace ${Math.round(s / 60)} min`;
  if (s < 86400) return `hace ${Math.round(s / 3600)} h`;
  return fecha(iso);
}

export function dinero(importe) {
  if (!importe) return '—';
  try {
    return new Intl.NumberFormat('es-AR', { style: 'currency', currency: importe.moneda }).format(importe.monto);
  } catch {
    return `${importe.monto} ${importe.moneda}`;
  }
}

export function corto(id) { return id ? `${String(id).slice(0, 8)}…` : '—'; }

const CLASE_ESTADO = {
  ENVIADA: 'ok', GENERADO: 'ok', RESUELTO: 'ok', CERRADO: 'neutro', EXITO: 'ok', FINALIZADO: 'ok',
  PENDIENTE: 'espera', EN_REVISION: 'info', ABIERTO: 'espera',
  FALLIDA: 'error', ERROR: 'error', CANCELADO: 'error',
};

const TEXTO_ESTADO = {
  ENVIADA: 'Enviada', PENDIENTE: 'Pendiente', FALLIDA: 'Fallida',
  GENERADO: 'Listo', ERROR: 'Con error',
  ABIERTO: 'Abierto', EN_REVISION: 'En revisión', RESUELTO: 'Resuelto', CERRADO: 'Cerrado',
  EXITO: 'Éxito',
};

export function chip(estado, texto) {
  return h('span', { class: `chip ${CLASE_ESTADO[estado] || ''}` }, texto || TEXTO_ESTADO[estado] || estado || '—');
}

export function campo(etiqueta, control, ayuda) {
  return h('div', { class: 'campo' }, h('label', {}, etiqueta), control, ayuda ? h('div', { class: 'ayuda' }, ayuda) : null);
}

export function seleccion(opciones, valor, atributos = {}) {
  return h('select', atributos, ...opciones.map(([v, t]) => h('option', { value: v, selected: v === valor }, t)));
}

/** Controles de paginación sobre la respuesta Pagina del contrato. */
export function paginador(pagina, irA) {
  if (!pagina || pagina.totalPaginas <= 1) return null;
  return h('div', { class: 'paginas' },
    `Página ${pagina.page + 1} de ${pagina.totalPaginas} · ${pagina.totalElementos} en total`,
    h('button', { class: 'boton borde chico', disabled: pagina.page === 0, onclick: () => irA(pagina.page - 1) }, '‹ Anterior'),
    h('button', { class: 'boton borde chico', disabled: pagina.page + 1 >= pagina.totalPaginas, onclick: () => irA(pagina.page + 1) }, 'Siguiente ›'));
}

export const esUuid = (v) => /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(String(v).trim());
