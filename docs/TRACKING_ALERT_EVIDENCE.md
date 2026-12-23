# Alertas de seguimiento: evidencia y reglas acordadas (2026-10-08)

## Alcance

Durante la jornada, con o sin pedido, el cliente solicita una posición cada 15 segundos. Las dos claves de intervalo de la jornada entregan 15 para que los clientes anteriores no reduzcan la frecuencia al volver a la sucursal. Los históricos conservan sus modos y las reglas para interpretar la evidencia anterior. El mapa de hoy utiliza las jornadas activas de la sucursal, independientemente de los pedidos del cuadre. Con el mapa visible se reciben puntos por SignalR y se concilian cada 15 segundos mediante una consulta sin pedidos. El mapa marca una muestra como desactualizada a los 30 segundos. La disponibilidad de despacho no puede extenderse por el modo anterior.

La política operativa de permanencia es 10 minutos, radio 20 m y al menos 90% de acuerdo entre lecturas evaluables. El centro es la mediana espacial de las muestras. Lecturas con precisión peor que el radio son neutrales; además se exige cobertura evaluable del 90% para no convertir tres lecturas buenas entre muchas desconocidas en una certeza falsa. Los huecos superiores al máximo entre 90 segundos y 1,5 intervalos esperados separan periodos; no se suman. Una lectura aislada ausente no divide una estadía si hay continuidad espacial. No se borran puntos por ser atípicos. El porcentaje es acuerdo de muestras, no probabilidad de una falta. Los antiguos campos de umbral/radio de sucursal se conservan por compatibilidad; la respuesta publica la regla efectiva y el formulario los muestra de solo lectura. No se modifica la tolerancia geográfica de la sede/destino.

La sede permanece exenta. En dirección de cliente, más de 20 minutos genera revisión. Solo se analizan jornadas cerradas; durante la jornada se recolecta GPS, sin permanencias provisionales. Los cambios de ruta sin desplazamiento físico no dividen una permanencia. El trabajador revisa jornadas cerradas cada 5 minutos para recuperar puntos atrasados, y antes de la transacción de cierre de caja se reconcilia únicamente la sucursal y período que se va a informar. Se clasifica por `RecordedAt`: el GPS sincronizado tarde puede corregir o retractar una inferencia manteniendo su identificador y revisiones. La duración reportada es «al menos» el intervalo entre primera y última lectura fiable, no necesariamente la hora real de salida. No se envían notificaciones push por permanencias: quedan para revisión en administración y en la auditoría diaria. El correo es una instantánea de puntos recibidos, corregible en registros posteriores pero no en el correo ya enviado.

## Estados del dispositivo

Las alertas administrativas de GPS/permisos requieren `evidence_version=2;source=android_state` y los valores independientes de Android. Un error de consulta es desconocido. Ubicación desactivada requiere 60 s de observación monotónica continua; quitar precisión/permiso usable es inmediato. La recuperación se asocia por `episode`. Los reportes legacy no se elevan a evidencia confirmada y se marcan como no verificables; no se alteran notas ni decisiones de revisión existentes.

El cliente consulta `ApplicationExitInfo` al volver a iniciar. Solo `REASON_USER_REQUESTED=10` en Android 14/API34 o superior se etiqueta como solicitud del usuario: versiones anteriores también usaban ese motivo para actualizaciones. `REASON_USER_STOPPED=11` no es el cierre manual de esta app. Reinicios/salidas técnicas son informativos; interrupciones sin prueba conservan causa desconocida. Ningún código de terminación identifica a la persona o prueba intención. Un proceso detenido no puede enviar un aviso inmediato: el servidor detecta silencio y la evidencia OS se completa cuando el proceso vuelve a ejecutar.

Estas son observaciones del cliente autenticado, no una atestación criptográfica del teléfono ni prueba disciplinaria. Se exige revisión humana; no se bloquean funciones ni se asignan sanciones automáticamente.

## Comunicación y notificaciones

Sin comunicación: aviso a los 3 min en modo activo; con cadencia de 5 min, no antes del siguiente reporte esperado más 60 s (6 min). Revisión a los 10 min. Se muestra última ubicación conocida con hora original, no una ubicación actual inventada.

Un error de transporte/API no se llama ausencia de Internet. El campo InternetAvailable desconocido permanece null. Las recuperaciones genéricas cierran el episodio y conservan historial; GPS/permisos y detención manual respaldada siguen pendientes de revisión aunque se recupere el servicio. No se deduce una falta a partir de repetición de cortes cortos.

- Las detecciones automáticas de seguimiento se registran en silencio. Solo administración y superadministración pueden revisar casos y ver el contador de pendientes en las sucursales autorizadas. Se conserva el correo del primer cierre de caja por sucursal y fecha de Colombia.
- Al remitir un caso a proceso disciplinario se crea un acceso personal de solo lectura por 168 horas y un único envío privado pendiente. La campanita muestra remisiones y novedades de permisos. La consulta por WhatsApp exige un código solicitado por el titular y funciona tras la liquidación sin abrir jornada. La evidencia se limita al caso y cinco minutos por lado, dentro del día y la jornada. Si se revierte la decisión o se retracta la evidencia se revoca el acceso.

## Compatibilidad y pruebas

La consulta privada agrega delivery_case_access con aislamiento por empresa. Se conservan las retenciones y la autorización de sucursal.

## Orden de publicación

Validar el head final sin archivos de transferencia ni workflows con permisos de escritura. Publicar primero la API compatible, después administración y finalmente la app por Google Play interno. No desinstalar la aplicación ni borrar su historial local para probar la actualización. Confirmar GPS apagado/encendido, permiso preciso, pantalla bloqueada, recuperación de comunicación y cierre de jornada en teléfonos reales antes de atribuir un caso a una persona.

## Activación controlada

1. Ejecutar `add_delivery_case_access.sql` antes de la API. Desplegar primero sin envíos. Comprobar la retención de los márgenes y el aislamiento por empresa. Las remisiones históricas quedan fuera.
2. Publicar el panel con la clave de Maps restringida al dominio. Verificar la ruta pública HTTPS `/mi-caso`. Para omitir la consulta del contador compilar con `VITE_DELIVERY_PENDING_COUNT=false`.
3. Validar la línea de autenticación de StaffMfa y las claves de Data Protection. Desde la campanita el titular puede confirmar el móvil de su ficha mediante un código de WhatsApp de cinco minutos. Se rechazan números compartidos y líneas operativas. La confirmación no activa MFA para el inicio de sesión. Solo recupera envíos pendientes por falta de verificación que conservan el mismo número y siguen vigentes. También se admiten teléfonos confirmados en `DeliveryCases:VerifiedPhones:{tenant}:{user}` o `StaffMfa:Accounts:{tenant}:{user}` si coinciden con la ficha.
4. Meta aprobó `consulta_caso_domiciliario` como utilidad en es_CO. Configurar `DeliveryCases:LinkTemplate` y `DeliveryCases:Language`. El botón «Consultar caso» usa `https://senorarroz.up.railway.app/mi-caso#{{1}}`. El código emplea `StaffMfa:WhatsAppTemplate`, caduca en cinco minutos, admite cinco intentos y exige 45 segundos entre envíos.
5. Revisar la cola pendiente y habilitar `DeliveryCases:DispatchEnabled=true` solo en el entorno piloto autorizado. La opción es global al proceso. Probar primero con datos ficticios. Confirmar entrega mediante webhook. Una aceptación de Meta aún no demuestra recepción. Conciliar estados inciertos sin reenviar automáticamente.
6. Distribuir Flutter por prueba interna. Usar `--dart-define=DELIVERY_INBOX=false` para ocultar la campanita. Los permisos siguen accesibles en la cuenta. Mantener la frecuencia GPS de la sucursal y comparar 15 y 30 segundos en recorridos equivalentes con pantalla apagada y sin cargador.

Para pausar envíos, desactivar DispatchEnabled y reiniciar el servicio. Para suspender también la consulta por enlace, establecer `DeliveryCases:LinksEnabled=false`. Revertir la remisión invalida ambos canales. Conservar la tabla, las revisiones y las ubicaciones pendientes. Antes de reactivar, revisar qué remisiones siguen vigentes. El acceso temporal no afecta la retención administrativa.
