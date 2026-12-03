// Operador: notificaciones enviadas por M8 (RF-8.1, 8.2), su seguimiento de
// entrega y reintentos controlados (RF-8.6), y avisos manuales.

import { api, idDePerfil, uuid } from './api.js';
import {
  h, vaciar, cargarEn, vacio, chip, fecha, hace, corto, conBoton, avisar, avisarError,
  modal, campo, seleccion, paginador, confirmar, esUuid,
} from './ui.js';

const CANAL = { EMAIL: ['📧', 'Email'], SMS: ['💬', 'SMS'], PUSH: ['🔔', 'Push'] };
const TIPOS = [
  'VIAJE_SOLICITADO', 'SOLICITUD_CANCELADA', 'BUSQUEDA_SIN_CONDUCTOR', 'VIAJE_ASIGNADO', 'VIAJE_ARRIBO_CONDUCTOR',
  'VIAJE_INICIADO', 'VIAJE_CANCELADO', 'VIAJE_FINALIZADO', 'RESERVA_CREADA', 'RESERVA_MODIFICADA', 'RESERVA_CONFIRMADA',
  'RESERVA_RECORDATORIO', 'RESERVA_ACTIVADA', 'RESERVA_CANCELADA', 'RESERVA_VENCIDA', 'PAGO_CAPTURADO', 'PAGO_FALLIDO',
  'REINTEGRO_REGISTRADO', 'LIQUIDACION_TRANSFERIDA',
];
export const legible = (tipo) => (tipo ? tipo.charAt(0) + tipo.slice(1).toLowerCase().replace(/_/g, ' ') : 'Aviso directo (soporte o manual)');

export function vistaAvisos(raiz, { alSalir }) {
  const filtros = { estado: '', canal: '', tipoEvento: '', destinatarioId: '' };
  const lista = h('div', {});
  let pagina = 0;

  const cargar = (p = pagina, silencioso = false) => {
    pagina = p;
    const pedir = () => api('GET', '/api/v1/notificaciones', { consulta: { ...filtros, page: pagina, size: 12 } });
    const dibujar = (res) => res.items.length
      ? h('div', {}, h('ul', { class: 'lista' }, ...res.items.map((n) => fila(n, () => cargar()))), paginador(res, cargar))
      : vacio('🔕', 'No hay notificaciones con esos filtros. Usá el simulador para generar eventos.');
    if (!silencioso) return cargarEn(lista, pedir, dibujar);
    // Actualización automática: no muestra el esqueleto para no parpadear.
    return pedir().then((res) => vaciar(lista, dibujar(res))).catch(() => {});
  };

  const sel = (clave, opciones) => {
    const s = seleccion(opciones, '');
    s.addEventListener('change', () => { filtros[clave] = s.value; cargar(0); });
    return s;
  };
  const destinatario = h('input', { type: 'text', placeholder: 'Id del destinatario' });
  destinatario.addEventListener('change', () => {
    const v = destinatario.value.trim();
    destinatario.classList.toggle('invalido', v !== '' && !esUuid(v));
    if (v === '' || esUuid(v)) { filtros.destinatarioId = v; cargar(0); }
  });

  vaciar(raiz,
    h('div', { class: 'fila entre' },
      h('div', {}, h('h1', {}, 'Avisos'),
        h('p', { class: 'subtitulo' }, 'Notificaciones de viajes, reservas, pagos y soporte, con su estado de entrega.')),
      h('div', { class: 'fila' },
        h('button', { class: 'boton secundario', onclick: () => cargar() }, '↻ Actualizar'),
        h('button', { class: 'boton', onclick: () => nuevo(() => cargar(0)) }, '+ Aviso manual'))),
    h('div', { class: 'tarjeta plana grilla cuatro' },
      sel('estado', [['', 'Todos los estados'], ['PENDIENTE', 'Pendientes'], ['ENVIADA', 'Enviadas'], ['FALLIDA', 'Fallidas']]),
      sel('canal', [['', 'Todos los canales'], ['EMAIL', 'Email'], ['SMS', 'SMS'], ['PUSH', 'Push']]),
      sel('tipoEvento', [['', 'Todos los tipos'], ...TIPOS.map((t) => [t, legible(t)])]),
      destinatario),
    h('div', { class: 'tarjeta' }, lista));

  cargar(0);
  const reloj = setInterval(() => cargar(pagina, true), 10000);
  alSalir(() => clearInterval(reloj));
}

function fila(n, recargar) {
  const [icono, canal] = CANAL[n.canal] || ['📨', n.canal];
  return h('li', { class: 'item clic', onclick: () => detalle(n, recargar) },
    h('div', { class: 'icono', title: canal }, icono),
    h('div', { class: 'cuerpo' },
      h('div', { class: 'titulo' }, n.asunto),
      h('div', { class: 'detalle' },
        `${legible(n.tipoEvento)} · ${canal} · para ${corto(n.destinatarioId)} · ${hace(n.creadoEn)}`,
        n.intentos > 1 ? ` · ${n.intentos} intentos` : '')),
    chip(n.estado));
}

function detalle(n, recargar) {
  modal('Notificación', ({ cerrar }) => {
    const intentos = h('div', {});
    const acciones = h('div', { class: 'pie' }, h('button', { class: 'boton borde', onclick: cerrar }, 'Cerrar'));
    if (n.estado === 'FALLIDA') {
      acciones.append(h('button', { class: 'boton', onclick: (e) => reintentar(e.currentTarget, n, () => { cerrar(); recargar(); }) }, '↻ Reintentar envío'));
    }
    cargarEn(intentos, () => api('GET', `/api/v1/notificaciones/${n.notificacionId}/intentos`),
      (res) => res.items.length
        ? h('ol', { class: 'linea' }, ...res.items.map((i) => h('li', {},
          h('div', { class: 'fila' }, `Intento ${i.numero} por ${(CANAL[i.canal] || [, i.canal])[1]}`, chip(i.resultado)),
          h('div', { class: 'tenue chico' }, fecha(i.realizadoEn), i.error ? ` · ${i.error}` : ''))))
        : h('p', { class: 'tenue' }, 'Todavía no hubo intentos: está en la cola de envío.'), { filas: 2 });

    return h('div', { class: 'apilado' },
      h('div', { class: 'fila entre' }, h('h3', {}, n.asunto), chip(n.estado)),
      h('div', { class: 'grilla dos chico' },
        dato('Tipo', legible(n.tipoEvento)),
        dato('Canal', (CANAL[n.canal] || [, n.canal])[1]),
        dato('Destinatario', n.destinatarioId, true),
        dato('Referencia', n.referencia ? `${n.referencia.tipo} ${n.referencia.id}` : '—', true),
        dato('Creada', fecha(n.creadoEn)),
        dato('Enviada', fecha(n.enviadoEn))),
      n.ultimoError ? h('div', { class: 'aviso error' }, `Último error: ${n.ultimoError}`) : null,
      h('h3', {}, 'Intentos de entrega'),
      intentos,
      acciones);
  });
}

const dato = (nombre, valor, mono = false) =>
  h('div', {}, h('div', { class: 'tenue' }, nombre), h('div', { class: mono ? 'mono' : '' }, valor));

async function reintentar(boton, n, alTerminar) {
  const ok = await confirmar('¿Reintentar el envío?', 'M8 hace un intento más por el mismo canal. Los intentos anteriores quedan registrados.', 'Reintentar');
  if (!ok) return;
  const clave = uuid();
  await conBoton(boton, async () => {
    try {
      await api('POST', `/api/v1/notificaciones/${n.notificacionId}/reintentos`, { clave });
      avisar('Reintento en curso. El estado se actualiza en unos segundos.');
      alTerminar();
    } catch (e) {
      avisarError(e);
    }
  });
}

function nuevo(alCrear) {
  const clave = uuid();
  modal('Aviso manual', ({ cerrar }) => {
    const destinatario = h('input', { type: 'text', placeholder: 'Id del usuario (UUID)' });
    const rol = seleccion([['CLIENTE', 'Pasajero'], ['CONDUCTOR', 'Conductor']], 'CLIENTE');
    const canal = seleccion([['PUSH', 'Push'], ['EMAIL', 'Email'], ['SMS', 'SMS']], 'PUSH');
    const asunto = h('input', { type: 'text', maxlength: 150, placeholder: 'Asunto' });
    const mensaje = h('textarea', { maxlength: 1000, placeholder: 'Mensaje' });
    const aviso = h('div', {});

    const usarDemo = async (perfil, rolDemo) => {
      try {
        destinatario.value = await idDePerfil(perfil);
        rol.value = rolDemo;
      } catch (e) { avisarError(e); }
    };

    const enviar = (boton) => {
      const errores = [];
      if (!esUuid(destinatario.value)) errores.push('El destinatario debe ser un UUID.');
      if (!asunto.value.trim()) errores.push('Falta el asunto.');
      if (!mensaje.value.trim()) errores.push('Falta el mensaje.');
      if (errores.length) { vaciar(aviso, h('div', { class: 'aviso error' }, errores.join(' '))); return; }
      return conBoton(boton, async () => {
        vaciar(aviso);
        try {
          await api('POST', '/api/v1/notificaciones', {
            clave,
            cuerpo: {
              destinatarioId: destinatario.value.trim(), rol: rol.value, canal: canal.value,
              asunto: asunto.value.trim(), mensaje: mensaje.value.trim(),
            },
          });
          cerrar();
          avisar('Aviso encolado para envío.');
          alCrear();
        } catch (e) {
          vaciar(aviso, h('div', { class: 'aviso error' }, e.detalle ? `${e.titulo}: ${e.detalle}` : e.titulo));
        }
      });
    };

    return h('div', { class: 'apilado' },
      campo('Destinatario', destinatario),
      h('div', { class: 'fila' },
        h('button', { class: 'boton borde chico', onclick: () => usarDemo('cliente', 'CLIENTE') }, 'Usar pasajero demo'),
        h('button', { class: 'boton borde chico', onclick: () => usarDemo('conductor', 'CONDUCTOR') }, 'Usar conductor demo')),
      h('div', { class: 'grilla dos' }, campo('Rol', rol), campo('Canal', canal)),
      campo('Asunto', asunto), campo('Mensaje', mensaje), aviso,
      h('div', { class: 'pie' },
        h('button', { class: 'boton borde', onclick: cerrar }, 'Cancelar'),
        h('button', { class: 'boton', onclick: (e) => enviar(e.currentTarget) }, 'Enviar')));
  });
}
