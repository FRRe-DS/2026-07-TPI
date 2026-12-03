// Pasajero: estado del viaje (historial CQRS) y QR de abordaje (RF-8.3).

import { api, sesionActual, uuid } from './api.js';
import { h, vaciar, cargarEn, vacio, chip, fecha, conBoton, avisar, avisarError, esUuid } from './ui.js';

const ESTADO_VIAJE = {
  SOLICITADO: ['espera', 'Buscando conductor'],
  ASIGNADO: ['info', 'Conductor asignado'],
  EN_CURSO: ['info', 'En viaje'],
  INICIADO: ['info', 'En viaje'],
  FINALIZADO: ['ok', 'Finalizado'],
  CANCELADO: ['error', 'Cancelado'],
};

export function vistaViaje(raiz, { alSalir }) {
  const entrada = h('input', { type: 'text', placeholder: 'Id del viaje (UUID)', value: localStorage.getItem('m8.viaje') || '' });
  const estado = h('div', {});
  const qr = h('div', {});

  const buscar = () => {
    const id = entrada.value.trim();
    entrada.classList.toggle('invalido', !esUuid(id));
    if (!esUuid(id)) {
      avisar('Ingresá un id de viaje válido (UUID).', 'error');
      return;
    }
    localStorage.setItem('m8.viaje', id);
    mostrarEstado(estado, id);
    mostrarQr(qr, id, alSalir);
  };
  entrada.addEventListener('keydown', (e) => { if (e.key === 'Enter') buscar(); });

  vaciar(raiz,
    h('h1', {}, 'Tu viaje'),
    h('p', { class: 'subtitulo' }, 'Seguí el estado del viaje y mostrá el QR al subir al auto.'),
    h('div', { class: 'tarjeta' },
      h('div', { class: 'fila' },
        h('div', { class: 'espaciador' }, entrada),
        h('button', { class: 'boton', onclick: buscar }, 'Ver viaje'))),
    h('div', { class: 'grilla dos' }, estado, qr));

  if (esUuid(entrada.value)) buscar();
  else {
    vaciar(estado, h('div', { class: 'tarjeta' }, vacio('🗺️', 'Ingresá el id de un viaje para ver su estado.')));
  }
}

function mostrarEstado(contenedor, viajeId) {
  const cuerpo = h('div', {});
  const actualizar = () => cargarEn(cuerpo,
    () => api('GET', `/api/v1/viajes/${viajeId}/historial`),
    (hist) => {
      if (!hist.items.length) {
        return vacio('⏳', 'Todavía no hay novedades de este viaje. La vista se actualiza con unos segundos de retraso.',
          h('button', { class: 'boton secundario', onclick: actualizar }, '↻ Actualizar'));
      }
      const [clase, texto] = ESTADO_VIAJE[hist.resumen?.estado] || ['', hist.resumen?.estado || '—'];
      return h('div', {},
        h('div', { class: 'fila entre abajo' },
          h('span', { class: `chip ${clase}` }, texto),
          h('button', { class: 'boton borde chico', onclick: actualizar }, '↻ Actualizar')),
        h('ol', { class: 'linea' }, ...hist.items.map((i) => h('li', {},
          h('div', { class: 'titulo' }, i.descripcion || i.evento),
          h('div', { class: 'tenue chico' }, fecha(i.ocurridoEn))))));
    });
  vaciar(contenedor, h('div', { class: 'tarjeta' }, h('h2', {}, 'Estado'), cuerpo));
  actualizar();
}

function mostrarQr(contenedor, viajeId, alSalir) {
  const cuerpo = h('div', { class: 'qr' },
    h('div', { class: 'estado-vacio' },
      h('div', { class: 'grande' }, '🔐'),
      h('div', {}, 'El QR es temporal y de un solo uso. El conductor lo escanea para iniciar el viaje.')));
  // Una clave por QR pedido: si se corta y el usuario reintenta, M8 devuelve el mismo QR.
  let clave = uuid();
  let reloj = null;
  alSalir(() => clearInterval(reloj));

  const generar = (boton) => conBoton(boton, async () => {
    try {
      const qr = await api('POST', `/api/v1/viajes/${viajeId}/qr`, {
        cuerpo: { clienteId: sesionActual().sub, validezSegundos: 300 },
        clave,
      });
      clave = uuid();
      dibujar(qr);
      avisar('QR listo. Mostralo al conductor.');
    } catch (e) {
      avisarError(e);
    }
  });

  const dibujar = (qr) => {
    clearInterval(reloj);
    const cuenta = h('div', { class: 'cuenta' });
    const est = h('div', {});
    const tick = () => {
      const s = Math.max(0, Math.round((new Date(qr.expiraEn).getTime() - Date.now()) / 1000));
      cuenta.textContent = `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`;
      vaciar(est, s > 0 ? chip('ENVIADA', 'Vigente') : chip('FALLIDA', 'Vencido: generá otro'));
      if (s === 0) clearInterval(reloj);
    };
    vaciar(cuerpo,
      h('img', { src: `data:image/png;base64,${qr.imagenPng}`, alt: 'Código QR del viaje' }),
      est, cuenta,
      // El código en texto: lo que lee el conductor al escanear. Sirve para la demo,
      // donde la app del conductor (M6) lo recibe pegado en lugar de escaneado.
      h('div', { class: 'fila codigo' },
        h('span', { class: 'mono' }, qr.token),
        h('button', {
          class: 'boton borde chico',
          onclick: () => navigator.clipboard.writeText(qr.token)
            .then(() => avisar('Código copiado.'), () => avisar('No se pudo copiar: seleccionalo a mano.', 'error')),
        }, 'Copiar código')),
      h('div', { class: 'tenue chico' }, 'Generar uno nuevo invalida el anterior.'));
    tick();
    reloj = setInterval(tick, 1000);
  };

  const boton = h('button', { class: 'boton ancho', onclick: (e) => generar(e.currentTarget) }, 'Generar QR de abordaje');
  vaciar(contenedor, h('div', { class: 'tarjeta apilado' }, h('h2', {}, 'QR para subir'), cuerpo, boton));
}

