// Soporte (RF-8.7): el pasajero o el conductor abren reclamos y ven su avance;
// el operador los atiende y cambia su estado.

import { api, sesionActual, uuid } from './api.js';
import {
  h, vaciar, cargarEn, vacio, chip, fecha, hace, corto, conBoton, avisar,
  modal, campo, seleccion, paginador, esUuid,
} from './ui.js';

const ESTADOS = [['', 'Todos'], ['ABIERTO', 'Abiertos'], ['EN_REVISION', 'En revisión'], ['RESUELTO', 'Resueltos'], ['CERRADO', 'Cerrados']];
const REFERENCIA = { VIAJE: ['🚗', 'Viaje'], RESERVA: ['📅', 'Reserva'], PAGO: ['💳', 'Pago'] };
const referencia = (tipo) => REFERENCIA[tipo] || ['❓', tipo];
const NOMBRE_ESTADO = { ABIERTO: 'Abierto', EN_REVISION: 'En revisión', RESUELTO: 'Resuelto', CERRADO: 'Cerrado' };
const estadoLegible = (e) => NOMBRE_ESTADO[e] || e;

// Transiciones que acepta M8 (PATCH /tickets/{id}).
const ACCIONES = {
  ABIERTO: [['EN_REVISION', 'Tomar el caso', '']],
  EN_REVISION: [['RESUELTO', 'Marcar resuelto', '']],
  RESUELTO: [['CERRADO', 'Cerrar', ''], ['EN_REVISION', 'Reabrir', 'borde']],
  CERRADO: [],
};

export function vistaSoporte(raiz) {
  const operador = sesionActual().perfil === 'operador';
  const filtros = { estado: '' };
  const lista = h('div', {});
  const metricas = h('div', {});
  let pagina = 0;

  const cargar = (p = 0) => {
    pagina = p;
    if (operador) cargarMetricas(metricas);
    return cargarEn(lista,
      () => api('GET', '/api/v1/tickets', { consulta: { ...filtros, page: pagina, size: 10 } }),
      (res) => res.items.length
        ? h('div', {}, h('ul', { class: 'lista' }, ...res.items.map((t) => h('li', {
          class: 'item clic', onclick: () => detalle(t.ticketId, operador, () => cargar(pagina)),
        },
        h('div', { class: 'icono' }, referencia(t.referencia.tipo)[0]),
        h('div', { class: 'cuerpo' },
          h('div', { class: 'titulo' }, t.titulo),
          h('div', { class: 'detalle' },
            `${referencia(t.referencia.tipo)[1]} ${corto(t.referencia.id)} · ${hace(t.creadoEn)}`,
            operador ? ` · ${t.rol === 'CONDUCTOR' ? 'Conductor' : 'Pasajero'} ${corto(t.usuarioId)}` : '')),
        chip(t.estado)))), paginador(res, cargar))
        : vacio('💬', operador ? 'No hay tickets con ese estado.' : 'No tenés reclamos. Si algo salió mal en un viaje, contanos.'));
  };

  const estado = seleccion(ESTADOS, '');
  estado.addEventListener('change', () => { filtros.estado = estado.value; cargar(0); });

  vaciar(raiz,
    h('div', { class: 'fila entre' },
      h('div', {}, h('h1', {}, operador ? 'Soporte' : 'Ayuda'),
        h('p', { class: 'subtitulo' }, operador ? 'Reclamos de pasajeros y conductores.' : 'Tus reclamos y su estado.')),
      h('div', { class: 'fila' },
        h('button', { class: 'boton secundario', onclick: () => cargar(pagina) }, '↻ Actualizar'),
        operador ? null : h('button', { class: 'boton', onclick: () => nuevo(() => cargar(0)) }, '+ Nuevo reclamo'))),
    operador ? metricas : null,
    h('div', { class: 'tarjeta' }, h('div', { class: 'fila entre abajo' }, h('h2', {}, 'Tickets'), h('div', {}, estado)), lista));
  cargar();
}

function cargarMetricas(contenedor) {
  return cargarEn(contenedor, () => api('GET', '/api/v1/tickets/metricas'), (m) => h('div', { class: 'grilla cuatro abajo' },
    ...[['Abiertos', m.abiertos], ['En revisión', m.enRevision], ['Resueltos', m.resueltos],
      ['Tiempo medio de resolución', `${Math.round(m.tiempoMedioResolucionMinutos)} min`]]
      .map(([n, v]) => h('div', { class: 'metrica' }, h('div', { class: 'valor' }, v), h('div', { class: 'nombre' }, n)))), { filas: 1 });
}

function nuevo(alCrear) {
  // La clave se fija al abrir el formulario: si el envío falla y se reintenta,
  // no se crean dos tickets.
  const clave = uuid();
  modal('Nuevo reclamo', ({ cerrar }) => {
    const tipo = seleccion([['VIAJE', 'Un viaje'], ['RESERVA', 'Una reserva'], ['PAGO', 'Un pago']], 'VIAJE');
    const id = h('input', { type: 'text', placeholder: 'Id (UUID)', value: localStorage.getItem('m8.viaje') || '' });
    const titulo = h('input', { type: 'text', maxlength: 150, placeholder: 'Ej.: El conductor no llegó' });
    const descripcion = h('textarea', { maxlength: 2000, placeholder: 'Contanos qué pasó' });
    const mensaje = h('div', {});

    const enviar = (boton) => {
      const errores = [];
      id.classList.toggle('invalido', !esUuid(id.value));
      titulo.classList.toggle('invalido', !titulo.value.trim());
      descripcion.classList.toggle('invalido', !descripcion.value.trim());
      if (!esUuid(id.value)) errores.push('El id debe ser un UUID.');
      if (!titulo.value.trim()) errores.push('Falta el título.');
      if (!descripcion.value.trim()) errores.push('Falta la descripción.');
      if (errores.length) {
        vaciar(mensaje, h('div', { class: 'aviso error' }, errores.join(' ')));
        return;
      }
      return conBoton(boton, async () => {
        vaciar(mensaje);
        try {
          const t = await api('POST', '/api/v1/tickets', {
            clave,
            cuerpo: {
              referencia: { tipo: tipo.value, id: id.value.trim() },
              titulo: titulo.value.trim(),
              descripcion: descripcion.value.trim(),
            },
          });
          cerrar();
          avisar(`Recibimos tu reclamo (#${corto(t.ticketId)}). Te avisamos cuando cambie.`);
          alCrear();
        } catch (e) {
          vaciar(mensaje, h('div', { class: 'aviso error' }, e.detalle ? `${e.titulo}: ${e.detalle}` : e.titulo,
            e.esConexion ? ' Podés volver a enviarlo: no se va a duplicar.' : ''));
        }
      });
    };

    return h('div', { class: 'apilado' },
      h('div', { class: 'grilla dos' }, campo('Sobre', tipo), campo('Id', id)),
      campo('Título', titulo), campo('Descripción', descripcion), mensaje,
      h('div', { class: 'pie' },
        h('button', { class: 'boton borde', onclick: cerrar }, 'Cancelar'),
        h('button', { class: 'boton', onclick: (e) => enviar(e.currentTarget) }, 'Enviar reclamo')));
  });
}

function detalle(ticketId, operador, alCambiar) {
  modal('Ticket', ({ cerrar }) => {
    const cuerpo = h('div', {});
    const dibujar = () => cargarEn(cuerpo,
      () => Promise.all([api('GET', `/api/v1/tickets/${ticketId}`), api('GET', `/api/v1/tickets/${ticketId}/historial`)]),
      ([t, hist]) => h('div', { class: 'apilado' },
        h('div', { class: 'fila entre' }, h('h3', {}, t.titulo), chip(t.estado)),
        h('p', {}, t.descripcion),
        h('div', { class: 'tenue chico' },
          `${referencia(t.referencia.tipo).join(' ')}: `, h('span', { class: 'mono' }, t.referencia.id)),
        t.resolucion ? h('div', { class: 'aviso ok' }, `Resolución: ${t.resolucion}`) : null,
        h('h3', {}, 'Historial'),
        h('ol', { class: 'linea' }, ...hist.items.map((c) => h('li', {},
          h('div', {}, c.estadoAnterior ? `${estadoLegible(c.estadoAnterior)} → ${estadoLegible(c.estadoNuevo)}` : 'Reclamo creado'),
          h('div', { class: 'tenue chico' }, fecha(c.cambiadoEn), c.motivo ? ` · ${c.motivo}` : '')))),
        operador ? acciones(t, () => { dibujar(); alCambiar(); }) : null,
        h('div', { class: 'pie' }, h('button', { class: 'boton borde', onclick: cerrar }, 'Cerrar'))));
    dibujar();
    return cuerpo;
  });
}

function acciones(t, alCambiar) {
  const opciones = ACCIONES[t.estado] || [];
  if (!opciones.length) return null;
  const resolucion = h('textarea', { maxlength: 1000, placeholder: 'Cómo se resolvió (se le envía al usuario)' });
  const mensaje = h('div', {});
  const cambiar = (boton, estado) => {
    if (estado === 'RESUELTO' && !resolucion.value.trim()) {
      resolucion.classList.add('invalido');
      vaciar(mensaje, h('div', { class: 'aviso error' }, 'Escribí la resolución antes de marcarlo resuelto.'));
      return;
    }
    return conBoton(boton, async () => {
      vaciar(mensaje);
      try {
        await api('PATCH', `/api/v1/tickets/${t.ticketId}`, {
          cuerpo: { estado, resolucion: estado === 'RESUELTO' ? resolucion.value.trim() : null, motivo: null },
        });
        avisar('Estado actualizado. Se notificó al usuario.');
        alCambiar();
      } catch (e) {
        vaciar(mensaje, h('div', { class: 'aviso error' }, e.detalle ? `${e.titulo}: ${e.detalle}` : e.titulo));
      }
    });
  };
  return h('div', { class: 'tarjeta plana apilado' },
    h('h3', {}, 'Atender'),
    t.estado === 'EN_REVISION' ? resolucion : null,
    mensaje,
    h('div', { class: 'fila' }, ...opciones.map(([estado, texto, clase]) =>
      h('button', { class: `boton ${clase}`, onclick: (e) => cambiar(e.currentTarget, estado) }, texto))));
}
