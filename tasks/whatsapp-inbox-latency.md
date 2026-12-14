# Latencia de la bandeja de WhatsApp

El 13 de diciembre de 2026, a las 4:59 p. m. de Bogotá, el despliegue del PR #231 elevó el p95 de la página de conversaciones de 0,20 s a 3,56 s y el del resumen de 0,35 s a 4,40 s.

- [x] Omitir la consulta de pedidos asistidos si la sede no recibe ayuda activa.
- [x] Limitar el acceso temporal a pedidos de la línea asistida y conservar los enlaces históricos por sesión.
- [x] Verificar etiquetas, reservas y contadores en PostgreSQL con la asistencia pendiente, activa y terminada.

En PostgreSQL local con 12.000 chats y unos 11.000 pedidos sintéticos, el p95 con asistencia pendiente fue de 44 ms para la página y 119 ms para el resumen. Con asistencia activa fue de 62 ms y 205 ms, respectivamente. El resumen de la versión anterior agotó el límite de 30 s en ese escenario.

El despliegue queda vinculado al [PR #233](https://github.com/savelasquezs/SenorArroz/pull/233). La comparación posterior se hace sobre las respuestas exitosas del despliegue en [Railway](https://railway.com/project/5cb08ee8-0129-4d5b-aba8-60b34cfeee58/service/9be76f28-e096-4e5e-802d-415524fa7696).

## Asistencia activa de Manrique a Santander

El 14 de diciembre de 2026, a las 2:27 p. m. de Bogotá, Santander aceptó la asistencia con despacho de Manrique. Con el mismo despliegue, el p95 subió a 3,26 s en la lista, 7,04 s en los contadores y 3,01 s en los pedidos del día de un chat.

La bandeja resuelve los IDs de pedidos asistidos una vez por solicitud. El resumen consulta los pedidos del día y la lista también incluye reservas pendientes. Cada consulta verifica la vigencia de la línea compartida. El detalle usa el mismo criterio de fecha y cliente que la consulta original.

Las etiquetas y los contadores agrupan los pedidos del día por conversación y cliente y los comparan con la fecha de corte de cada conversación. La última sesión comercial se consulta una vez por chat.

Después de ese cambio, los tres endpoints aún compartían una consulta de pedidos que PostgreSQL compilaba con JIT. En un análisis de solo lectura sobre producción esa consulta tardó 1,62 s con JIT y 4 ms sin JIT en la sesión de diagnóstico. Los lotes usan ahora uniones por el vínculo directo y por el vínculo histórico de sesión para que el plan se mantenga bajo el umbral de compilación.
