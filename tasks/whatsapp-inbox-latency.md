# Latencia de la bandeja de WhatsApp

El 13 de diciembre de 2026, a las 4:59 p. m. de Bogotá, el despliegue del PR #231 elevó el p95 de la página de conversaciones de 0,20 s a 3,56 s y el del resumen de 0,35 s a 4,40 s.

- [x] Omitir la consulta de pedidos asistidos si la sede no recibe ayuda activa.
- [x] Limitar el acceso temporal a pedidos de la línea asistida y conservar los enlaces históricos por sesión.
- [x] Verificar etiquetas, reservas y contadores en PostgreSQL con la asistencia pendiente, activa y terminada.

En PostgreSQL local con 12.000 chats y unos 11.000 pedidos sintéticos, el p95 con asistencia pendiente fue de 44 ms para la página y 119 ms para el resumen. Con asistencia activa fue de 62 ms y 205 ms, respectivamente. El resumen de la versión anterior agotó el límite de 30 s en ese escenario.

El despliegue queda vinculado al [PR #233](https://github.com/savelasquezs/SenorArroz/pull/233). La comparación posterior se hace sobre las respuestas exitosas del despliegue en [Railway](https://railway.com/project/5cb08ee8-0129-4d5b-aba8-60b34cfeee58/service/9be76f28-e096-4e5e-802d-415524fa7696).
