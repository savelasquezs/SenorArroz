# Latencia de la bandeja de WhatsApp

El 13 de diciembre de 2026, a las 4:59 p. m. de Bogotá, el despliegue del PR #231 elevó el p95 de la página de conversaciones de 0,20 s a 3,56 s y el del resumen de 0,35 s a 4,40 s.

- [x] Omitir la consulta de pedidos asistidos si la sede no recibe ayuda activa.
- [x] Limitar el acceso temporal a pedidos de la línea asistida y conservar los enlaces históricos por sesión.
- [ ] Verificar etiquetas, reservas y contadores en PostgreSQL con la asistencia pendiente, activa y terminada.
- [ ] Desplegar y comparar el p95 de `conversations/page` e `inbox-summary` con el de producción previo al incidente.
