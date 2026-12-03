// Operador: simulador de los módulos que le informan hitos a M8 (M5, M6, M7).
// Manda POST /api/v1/eventos con el formato EventoEntrada del contrato, igual
// que lo harían ellos. Sirve para la demo cuando esos módulos no están levantados.

import { api, idDePerfil, uuid } from './api.js';
import { h, vaciar, chip, campo, conBoton, avisar, avisarError, esUuid, corto } from './ui.js';
import { legible } from './avisos.js';

const PASOS = [
  { tipo: 'VIAJE_SOLICITADO', origen: 'M5', icono: '📍' },
  { tipo: 'VIAJE_ASIGNADO', origen: 'M5', icono: '🧑‍✈️' },
  { tipo: 'VIAJE_ARRIBO_CONDUCTOR', origen: 'M6', icono: '📌' },
  { tipo: 'VIAJE_INICIADO', origen: 'M6', icono: '▶️' },
  { tipo: 'VIAJE_FINALIZADO', origen: 'M6', icono: '🏁' },
  { tipo: 'PAGO_CAPTURADO', origen: 'M7', icono: '💳' },
];
const CANCELAR = { tipo: 'VIAJE_CANCELADO', origen: 'M6', icono: '✕' };
const RECORRIDO = ['VIAJE_SOLICITADO', 'VIAJE_ASIGNADO', 'VIAJE_ARRIBO_CONDUCTOR', 'VIAJE_INICIADO', 'VIAJE_FINALIZADO', 'PAGO_CAPTURADO'];

const esperar = (ms) => new Promise((r) => setTimeout(r, ms));

export function vistaSimulador(raiz) {
  const ids = { cliente: null, conductor: null };
  const viaje = h('input', { type: 'text', value: localStorage.getItem('m8.viaje') || uuid() });
  const email = h('input', { type: 'email', placeholder: 'Opcional: pasajero@ejemplo.com (llega a Mailpit)' });
  const monto = h('input', { type: 'number', min: 0, step: '0.01', value: '4500' });
  const personas = h('div', { class: 'tenue chico' }, 'Obteniendo los ids del pasajero y el conductor demo…');
  const registro = h('ol', { class: 'linea' });
  let pagoId = uuid();

  const nuevoViaje = () => {
    viaje.value = uuid();
    pagoId = uuid();
    localStorage.setItem('m8.viaje', viaje.value);
    vaciar(registro);
    avisar('Viaje nuevo listo para simular.', 'info');
  };

  const cuerpo = (paso) => {
    const viajeId = viaje.value.trim();
    const destinatarios = [
      { usuarioId: ids.cliente, rol: 'CLIENTE', ...(email.value.trim() ? { email: email.value.trim() } : {}) },
    ];
    if (paso.tipo !== 'VIAJE_SOLICITADO' && paso.tipo !== 'PAGO_CAPTURADO') {
      destinatarios.push({ usuarioId: ids.conductor, rol: 'CONDUCTOR' });
    }
    const detalle = {
      origen: 'Av. Sarmiento 1200, Resistencia',
      destino: 'Plaza 25 de Mayo, Resistencia',
      tipoVehiculo: 'AUTO',
      conductorId: paso.tipo === 'VIAJE_ASIGNADO' ? ids.conductor : undefined,
      motivo: paso.tipo === 'VIAJE_CANCELADO' ? 'cambio de planes' : undefined,
      importe: ['VIAJE_FINALIZADO', 'PAGO_CAPTURADO'].includes(paso.tipo)
        ? { monto: Number(monto.value || 0), moneda: 'ARS' } : undefined,
    };
    return {
      eventoId: uuid(),
      tipo: paso.tipo,
      origen: paso.origen,
      ocurridoEn: new Date().toISOString(),
      viajeId,
      pagoId: paso.tipo === 'PAGO_CAPTURADO' ? pagoId : undefined,
      destinatarios,
      detalle,
    };
  };

  const listo = () => {
    if (!ids.cliente || !ids.conductor) {
      avisar('Todavía no se obtuvieron los ids demo. Revisá que Keycloak esté levantado.', 'error');
      return false;
    }
    if (!esUuid(viaje.value)) {
      viaje.classList.add('invalido');
      avisar('El id del viaje debe ser un UUID.', 'error');
      return false;
    }
    viaje.classList.remove('invalido');
    localStorage.setItem('m8.viaje', viaje.value.trim());
    return true;
  };

  const enviar = async (paso) => {
    const linea = h('li', {}, h('div', { class: 'fila' }, `${paso.icono} ${legible(paso.tipo)} (como ${paso.origen})`, chip('PENDIENTE', 'Enviando…')));
    registro.prepend(linea);
    try {
      // Con token de servicio: así informan los eventos M5, M6 y M7.
      await api('POST', '/api/v1/eventos', { cuerpo: cuerpo(paso), como: 'servicio' });
      vaciar(linea, h('div', { class: 'fila' }, `${paso.icono} ${legible(paso.tipo)} (como ${paso.origen})`, chip('ENVIADA', 'Recibido')),
        h('div', { class: 'tenue chico' }, new Date().toLocaleTimeString('es-AR', { hour12: false })));
      return true;
    } catch (e) {
      vaciar(linea, h('div', { class: 'fila' }, `${paso.icono} ${legible(paso.tipo)}`, chip('FALLIDA', 'Rechazado')),
        h('div', { class: 'tenue chico' }, e.detalle || e.titulo));
      return false;
    }
  };

  const boton = (paso, clase = 'secundario') => h('button', {
    class: `boton ${clase}`,
    onclick: (e) => listo() && conBoton(e.currentTarget, () => enviar(paso)),
  }, `${paso.icono} ${legible(paso.tipo)}`);

  const recorrer = (b) => listo() && conBoton(b, async () => {
    for (const tipo of RECORRIDO) {
      const ok = await enviar(PASOS.find((p) => p.tipo === tipo));
      if (!ok) { avisar('El recorrido se detuvo: M8 rechazó un evento.', 'error'); return; }
      await esperar(1200);
    }
    avisar('Viaje completo simulado. Mirá Avisos y Comprobantes.');
  });

  vaciar(raiz,
    h('h1', {}, 'Simulador'),
    h('p', { class: 'subtitulo' }, 'Envía a M8 los mismos eventos que mandarían M5, M6 y M7, para ver los avisos y el comprobante.'),
    h('div', { class: 'grilla dos' },
      h('div', { class: 'tarjeta apilado' },
        h('h2', {}, 'Datos del viaje'),
        campo('Id del viaje', viaje),
        h('button', { class: 'boton borde chico', onclick: nuevoViaje }, '+ Viaje nuevo'),
        campo('Email del pasajero', email, 'Sin email, los avisos salen por push (como acordamos con los demás módulos).'),
        campo('Importe del viaje (ARS)', monto),
        personas),
      h('div', { class: 'tarjeta apilado' },
        h('h2', {}, 'Eventos'),
        h('button', { class: 'boton ancho', onclick: (e) => recorrer(e.currentTarget) }, '▶ Simular viaje completo'),
        h('div', { class: 'grilla dos' }, ...PASOS.map((p) => boton(p)), boton(CANCELAR, 'borde')),
        h('h3', {}, 'Registro'),
        registro)));

  Promise.all([idDePerfil('cliente'), idDePerfil('conductor')])
    .then(([c, d]) => {
      ids.cliente = c;
      ids.conductor = d;
      vaciar(personas, `Pasajero demo: ${corto(c)} · Conductor demo: ${corto(d)}. Entrando como Pasajero vas a ver el comprobante y el QR de este viaje.`);
    })
    .catch((e) => { vaciar(personas, h('div', { class: 'aviso error' }, e.titulo)); avisarError(e); });
}
