// Comprobantes (RF-8.4) y su reenvío (RF-8.5).
// El pasajero ve solo los suyos; el operador ve todos y filtra por cliente o viaje.

import { api, sesionActual, uuid } from './api.js';
import {
  h, vaciar, cargarEn, vacio, chip, fecha, dinero, corto, conBoton, avisar, avisarError,
  modal, campo, seleccion, paginador, esUuid,
} from './ui.js';

const MOTIVO = {
  FINALIZACION_VIAJE: ['🏁', 'Viaje finalizado'],
  PAGO: ['💳', 'Pago'],
  REINTEGRO: ['↩️', 'Reintegro'],
};

export function vistaComprobantes(raiz) {
  const operador = sesionActual().perfil === 'operador';
  const filtros = { clienteId: '', viajeId: '' };
  const lista = h('div', {});
  let pagina = 0;

  const cargar = (p = 0) => {
    pagina = p;
    return cargarEn(lista,
      () => api('GET', '/api/v1/comprobantes', { consulta: { ...filtros, page: pagina, size: 10 } }),
      (res) => res.items.length
        ? h('div', {}, h('ul', { class: 'lista' }, ...res.items.map((c) => item(c, operador, () => cargar(pagina)))),
          paginador(res, cargar))
        : vacio('🧾', operador ? 'No hay comprobantes con esos filtros.' : 'Todavía no tenés comprobantes. Se generan al terminar un viaje o un pago.'));
  };

  const filtro = (clave, etiqueta) => {
    const input = h('input', { type: 'text', placeholder: etiqueta });
    input.addEventListener('change', () => {
      const v = input.value.trim();
      input.classList.toggle('invalido', v !== '' && !esUuid(v));
      if (v === '' || esUuid(v)) { filtros[clave] = v; cargar(0); }
    });
    return input;
  };

  vaciar(raiz,
    h('div', { class: 'fila entre' },
      h('div', {}, h('h1', {}, 'Comprobantes'),
        h('p', { class: 'subtitulo' }, operador ? 'Todos los comprobantes emitidos por M8.' : 'Tus comprobantes de viajes y pagos.')),
      h('button', { class: 'boton secundario', onclick: () => cargar(pagina) }, '↻ Actualizar')),
    operador ? h('div', { class: 'tarjeta plana grilla dos' }, filtro('clienteId', 'Filtrar por id de cliente'), filtro('viajeId', 'Filtrar por id de viaje')) : null,
    h('div', { class: 'tarjeta' }, lista));
  cargar();
}

function item(c, operador, recargar) {
  const [icono, titulo] = MOTIVO[c.motivo] || ['🧾', c.motivo];
  const listo = c.estado === 'GENERADO';
  return h('li', { class: 'item' },
    h('div', { class: 'icono' }, icono),
    h('div', { class: 'cuerpo' },
      h('div', { class: 'titulo' }, `${titulo} · ${dinero(c.importe)}`),
      h('div', { class: 'detalle' },
        `Viaje ${corto(c.viajeId)} · ${fecha(c.emitidoEn || c.creadoEn)}`,
        operador ? ` · Cliente ${corto(c.clienteId)}` : '')),
    c.estado === 'PENDIENTE' ? chip('PENDIENTE', 'Generándose…') : chip(c.estado),
    h('div', { class: 'fila' },
      listo ? h('button', { class: 'boton borde chico', onclick: (e) => descargar(e.currentTarget, c) }, 'PDF') : null,
      listo ? h('button', { class: 'boton chico', onclick: () => reenviar(c) }, 'Reenviar') : null,
      c.estado === 'PENDIENTE' ? h('button', { class: 'boton borde chico', onclick: recargar }, '↻') : null));
}

function descargar(boton, c) {
  return conBoton(boton, async () => {
    try {
      const pdf = await api('GET', `/api/v1/comprobantes/${c.comprobanteId}/pdf`, { binario: true });
      const url = URL.createObjectURL(pdf);
      const a = h('a', { href: url, download: `comprobante-${c.comprobanteId}.pdf` });
      document.body.append(a);
      a.click();
      a.remove();
      setTimeout(() => URL.revokeObjectURL(url), 10000);
    } catch (e) {
      avisarError(e);
    }
  });
}

function reenviar(c) {
  // Misma clave mientras el modal esté abierto: reintentar no reenvía dos veces.
  const clave = uuid();
  modal('Reenviar comprobante', ({ cerrar }) => {
    const canal = seleccion([['EMAIL', 'Email'], ['PUSH', 'Notificación en la app'], ['SMS', 'SMS']], 'EMAIL');
    const mensaje = h('div', {});
    const enviar = (boton) => conBoton(boton, async () => {
      vaciar(mensaje);
      try {
        await api('POST', `/api/v1/comprobantes/${c.comprobanteId}/reenvios`, { cuerpo: { canal: canal.value }, clave });
        cerrar();
        avisar('Listo: el comprobante se reenvía en unos segundos.');
      } catch (e) {
        vaciar(mensaje, h('div', { class: 'aviso error' }, e.detalle ? `${e.titulo}: ${e.detalle}` : e.titulo));
      }
    });
    return h('div', { class: 'apilado' },
      h('p', { class: 'tenue' }, `${(MOTIVO[c.motivo] || [, c.motivo])[1]} del viaje ${corto(c.viajeId)}, ${dinero(c.importe)}.`),
      campo('Enviar por', canal, 'Si no hay contacto para el canal elegido, M8 lo informa.'),
      mensaje,
      h('div', { class: 'pie' },
        h('button', { class: 'boton borde', onclick: cerrar }, 'Cancelar'),
        h('button', { class: 'boton', onclick: (e) => enviar(e.currentTarget) }, 'Reenviar')));
  });
}
