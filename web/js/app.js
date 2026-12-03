// Interfaz web de M8: elige el perfil, arma la barra y muestra cada sección.

import { PERFILES, entrar, salir, sesionActual } from './api.js';
import { h, vaciar, avisarError, cargando, errorConReintento } from './ui.js';
import { vistaViaje } from './viaje.js';
import { vistaComprobantes } from './comprobantes.js';
import { vistaSoporte } from './soporte.js';
import { vistaAvisos } from './avisos.js';
import { vistaSimulador } from './simulador.js';

const SECCIONES = {
  cliente: [
    ['viaje', 'Viaje', vistaViaje],
    ['comprobantes', 'Comprobantes', vistaComprobantes],
    ['ayuda', 'Ayuda', vistaSoporte],
  ],
  conductor: [
    ['ayuda', 'Ayuda', vistaSoporte],
  ],
  operador: [
    ['avisos', 'Avisos', vistaAvisos],
    ['soporte', 'Soporte', vistaSoporte],
    ['comprobantes', 'Comprobantes', vistaComprobantes],
    ['simulador', 'Simulador', vistaSimulador],
  ],
};

const DESCRIPCION = {
  cliente: 'Seguí tu viaje, mostrá el QR para subir, descargá tus comprobantes y pedí ayuda.',
  conductor: 'Reportá problemas de un viaje y seguí el estado de tus reclamos.',
  operador: 'Seguimiento de avisos, atención de reclamos, comprobantes y simulador de eventos.',
};

const app = document.getElementById('app');
let limpiezas = [];

function limpiar() {
  limpiezas.forEach((f) => f());
  limpiezas = [];
}

function portada() {
  limpiar();
  document.title = 'M8 · Movilidad';
  const tarjeta = (clave) => {
    const p = PERFILES[clave];
    const boton = h('button', { class: 'perfil-op', onclick: () => ingresar(clave, boton) },
      h('div', { class: 'emoji' }, p.emoji), h('h3', {}, p.nombre), h('p', {}, DESCRIPCION[clave]));
    return boton;
  };
  vaciar(app, h('div', { class: 'portada' }, h('div', { class: 'portada-caja' },
    h('h1', {}, 'Movilidad · M8'),
    h('p', {}, 'Notificaciones, documentos y soporte de la plataforma. Elegí con qué perfil entrar.'),
    h('div', { class: 'perfiles' }, ...Object.keys(PERFILES).map(tarjeta)),
    h('p', { class: 'chico arriba' }, 'Demo del Grupo 7. Cada perfil usa un token del Keycloak de la cátedra.'))));
}

async function ingresar(perfil, boton) {
  const original = [...boton.childNodes];
  boton.disabled = true;
  vaciar(boton, cargando(`Entrando como ${PERFILES[perfil].nombre.toLowerCase()}…`));
  try {
    await entrar(perfil);
    const destino = `#${SECCIONES[perfil][0][0]}`;
    if (location.hash === destino) mostrar();
    else location.hash = destino; // hashchange llama a mostrar()
  } catch (e) {
    vaciar(boton, ...original);
    boton.disabled = false;
    avisarError(e);
  }
}

function mostrar() {
  const sesion = sesionActual();
  if (!sesion) return portada();
  limpiar();

  const secciones = SECCIONES[sesion.perfil];
  const actual = secciones.find(([id]) => `#${id}` === location.hash) || secciones[0];
  const [id, nombre, vista] = actual;
  document.title = `${nombre} · M8`;

  const contenido = h('main', {});
  vaciar(app,
    h('header', { class: 'barra' }, h('div', { class: 'barra-interior' },
      h('div', { class: 'marca' }, 'Movilidad', h('small', {}, 'M8')),
      h('nav', { class: 'pestanas' }, ...secciones.map(([sid, snombre]) => h('button', {
        class: `pestana ${sid === id ? 'activa' : ''}`,
        onclick: () => { location.hash = sid; },
      }, snombre))),
      h('div', { class: 'perfil' },
        h('span', { class: 'chip' }, `${PERFILES[sesion.perfil].emoji} ${PERFILES[sesion.perfil].nombre}`),
        h('button', { class: 'boton secundario chico', onclick: () => { salir(); location.hash = ''; portada(); } }, 'Salir')))),
    contenido);

  try {
    vista(contenido, { alSalir: (f) => limpiezas.push(f) });
  } catch (e) {
    vaciar(contenido, errorConReintento({ titulo: 'No se pudo mostrar la sección', detalle: String(e) }, mostrar));
  }
}

window.addEventListener('hashchange', () => { if (sesionActual()) mostrar(); });

// Al recargar la página se recupera el perfil elegido (el token se pide de nuevo).
const guardado = sessionStorage.getItem('m8.perfil');
if (guardado && PERFILES[guardado]) {
  vaciar(app, h('div', { class: 'portada' }, cargando('Recuperando la sesión…')));
  entrar(guardado).then(mostrar).catch((e) => { salir(); portada(); avisarError(e); });
} else {
  portada();
}
