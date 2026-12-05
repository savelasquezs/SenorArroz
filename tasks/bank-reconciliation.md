# Conciliación bancaria de Señor Arroz

## Piloto de Santander

- [x] Reconocer transferencias directas, pagos por llave y QR en las alertas de Outlook.
- [x] Proponer comprobantes del chat vinculado cuando la jornada tenga un solo pedido compatible, una sola imagen entrante y un solo pago del pedido. Si falta la imagen, revisar el día siguiente únicamente si el chat sigue sin otro pedido. La hora de registro del pago no acota esta búsqueda. Cuando hay más de una opción, el cajero selecciona la imagen desde el chat.
- [x] Ofrecer candidatos por importe en **Verificar transferencias**. El nombre ordena sugerencias. La fecha y el minuto corresponden a la operación.
- [x] Registrar una sola decisión por abono con auditoría. Mantener en revisión los anticipos, las liquidaciones de aplicaciones y los pagos con evidencia en conflicto.
- [x] Validar el buzón real por Microsoft Graph y confirmar la importación del aviso del pedido 10778.
- [x] Cruzar el 3 de diciembre de 2026 los chats de Santander con las alertas de Outlook en modo observación.
- [x] Validar el lector visual del backend con la credencial actual de OpenAI y un comprobante sintético.
- [ ] Medir los aciertos y los casos pendientes durante la operación del piloto.
- [ ] Solicitar aprobación para activar la confirmación automática en producción después de la aceptación.

## Pruebas del 3 de diciembre de 2026

| Comprobación | Resultado |
| --- | --- |
| Reproducción del texto anonimizado con el parser de .NET | 11 de 11 alertas de una cuenta. Seis directas, una por llave y cuatro QR. |
| Importe repetido para la misma cuenta | Un grupo. |
| Importe y minuto repetidos para la misma cuenta | Cero grupos en la muestra. |
| Referencia bancaria explícita en la muestra | Cero. |
| Pagos Bancolombia registrados en Santander | 14. Trece con conversación asociada. |
| Imágenes revisadas con OCR local en chats de clientes con pago asociado | Diez. Todas tenían importe, fecha, minuto y cuenta de destino legibles. |
| Coincidencias únicas en comprobante, pago del POS y alerta de Outlook | Cinco por valor, fecha, minuto y destino. Dos correspondían a un monto repetido que el minuto permitió distinguir. |
| Comprobantes y pagos sin una alerta del mismo importe en el correo consultado | Cinco. Quedan en revisión. |
| Verificaciones escritas en producción durante el cruce | Cero. |
| Diálogo en Chrome con evidencia de prueba | Verificado a 320 y 1280 px. Dos candidatos, foco dentro del diálogo, enlace al chat y confirmación manual. |
| Regresión local | 23 pruebas de backend y 105 de frontend aprobadas. Builds de API y frontend completados. |
| Microsoft Graph en pruebas locales | Respuestas simuladas para consentimiento, notificación, delta, deduplicación y rechazo con autenticación inválida. |

## Configuración local

1. Ejecutar `SenorArroz.Infrastructure/Scripts/add_bank_reconciliation.sql` en una base de desarrollo con las funciones de aislamiento ya instaladas. La API necesita las cuatro tablas al habilitar el piloto.
2. Registrar una aplicación web de Microsoft que admita cuentas personales. Configurar la redirección HTTPS `/api/bankpayments/reconciliation/outlook/callback`. El consentimiento delegado usa `Mail.Read`, `offline_access` y `User.Read` para validar la identidad del buzón.
3. Guardar los valores en la configuración privada del backend. Estas son las claves para el piloto de Santander.

```text
BankReconciliation__PublicBaseUrl
BankReconciliation__ClientId
BankReconciliation__ClientSecret
BankReconciliation__ClientSecretExpiresAtUtc
BankReconciliation__Model
BankReconciliation__Tenants__1__Enabled
BankReconciliation__Tenants__1__OutlookSyncEnabled
BankReconciliation__Tenants__1__MailboxAddress
BankReconciliation__Tenants__1__FolderId
BankReconciliation__Tenants__1__ClientState
BankReconciliation__Tenants__1__SyncFromUtc
BankReconciliation__Tenants__1__Banks__1__LastFour
Integrations__EncryptionKey
OPENAI_API_KEY
```

Usar un `ClientState` aleatorio de al menos 32 caracteres. `LastFour` recibe los últimos cuatro dígitos de la cuenta real asignada a ese banco del POS. Si varias sedes usan una misma cuenta física, usar el mismo destino en su configuración. Si dos cuentas distintas terminan en los mismos cuatro dígitos, mantenerlas fuera del piloto hasta disponer de un dato que las distinga.

Al renovar la credencial de Entra, actualizar su valor privado y su fecha de vencimiento ISO 8601 en Railway en el mismo cambio. El POS muestra el aviso al superadministrador en Pedidos durante los últimos 30 días y mientras la credencial esté vencida.

4. Para validar solo el correo, configurar `OutlookSyncEnabled=true` y `Enabled=false` para el piloto. En una sesión de Superadmin, abrir Pedidos, pulsar **Conectar Outlook** y completar el consentimiento en Microsoft. El callback verifica el buzón y la carpeta antes de guardar el token protegido.
5. Para Santander, habilitar solo el banco Bancolombia de esa sede, ID 1 en el POS actual. La regla de valor y minuto exige una cuenta de destino legible que coincida con la del correo y la del pago. Mantener vacía la lista `BankReconciliation__Tenants__1__Banks__1__AutomaticFormats` durante la observación. Los formatos configurables después de la validación son `direct`, `key` y `qr`. El backend espera a que la sincronización de Outlook esté al día antes de escribir una verificación automática.

Las credenciales y las imágenes permanecen fuera de Git. El piloto usa los chats y el correo. La importación del extracto corresponde al cuadre final de una segunda entrega.


## Primer abono del piloto de Santander

- El 4 de diciembre de 2026, el comprobante del pedido `10778` y el aviso original de Bancolombia indicaron COP 69.000 a las 18:01 en la misma cuenta. Outlook recibió el aviso a las 18:02. La prueba local reprodujo el formato y aceptó 18:01 frente a 18:01. El comparador descartó 18:02 frente a 18:01.
- Outlook recibió el original con DKIM y DMARC aprobados para el dominio de Bancolombia. Cloudflare recibió la redirección a las 18:02:33 y la rechazó antes de ejecutar el Worker por fallo de DMARC y DKIM, aunque ARC pasó. La copia disponible en Outlook contiene enlaces reescritos y su cuerpo ya difiere del hash DKIM original.
- El aviso quedó sin registrar en el POS. El pedido siguió a la espera de alerta, con la verificación en manos del cajero. Para conservar Outlook como buzón de origen, queda pendiente habilitar el acceso directo por Microsoft Graph.
- Se retiraron la redirección, la ruta, el subdominio, el Worker y su integración en la API. Se conserva el piloto de Santander en modo observación para la conexión por Microsoft Graph.

## Diagnóstico de autorización

- Outlook del piloto usa una cuenta personal. El backend pide el consentimiento delegado `Mail.Read`, `User.Read` y `offline_access`. `Mail.Read` cubre el buzón y la configuración del piloto acota la lectura a la carpeta elegida.
- El registro inicial devolvía `AADSTS16000` porque la cuenta personal no tenía un directorio propio. Se creó el directorio y se registró la aplicación Web **Señor Arroz - Conciliación Santander** para cuentas personales, con `Mail.Read` y `User.Read` delegados.
- Para el backend público actual de Railway, la redirección Web que debe registrarse en Microsoft Entra es `https://senorarrozapi.up.railway.app/api/bankpayments/reconciliation/outlook/callback` si el piloto se sirve desde ese entorno. El consentimiento se inicia cuando la ruta esté desplegada y la aplicación esté configurada.
- Prueba del 4 de diciembre de 2026. La credencial configurada como `OPENAI_API_KEY` en el servicio `SenorArroz` devolvió `401 invalid_api_key` al consultar el modelo `gpt-6.1-terra`. La corrección es reemplazar la variable de servidor con una clave activa del proyecto de OpenAI que se usará para el piloto y validar `POST /v1/chat/completions` con un comprobante sintético.

## Verificación en producción del 4 de diciembre de 2026

- El callback de Microsoft Graph devolvió HTTP 200 a las 21:10 de Bogotá. El buzón quedó autorizado, al día por consulta delta y con una suscripción activa.
- Se importaron 33 avisos con fecha de operación del 3 y 4 de diciembre. Para el pedido `10778` hubo un único aviso de COP 69.000 a las 18:01 del día 4. El comprobante guardado coincidió en valor, fecha, minuto y cuenta de destino. El aviso llegó a Outlook a las 18:02 y se importó a las 21:10 tras conectar el buzón.
- El pago ya figuraba verificado a las 18:39, antes de conectar Outlook. La prueba observó la coincidencia de valor y minuto sin crear una verificación adicional.
- La credencial actual de OpenAI en Railway devolvió HTTP 200 con `gpt-6.1-terra` y un comprobante sintético. Se recuperaron el valor, el minuto de operación y la referencia con ceros iniciales.

## Comprobantes de domiciliarios

- La línea de coexistencia de Santander se identifica con `BankReconciliation__Tenants__1__CourierLineId`. El domiciliario envía una imagen individual con el texto `Pedido 032`, donde los dígitos corresponden al pedido visible en el POS. Si el sufijo coincide con varios pedidos, se solicita un número más largo.
- Aplicar `add_bank_reconciliation_couriers.sql` antes de desplegar el backend. Para observar el piloto, habilitar la conciliación y mantener vacía la lista `AutomaticFormats` de la cuenta.
- En Pedidos, **Procesar pendientes** crea o retoma un lote por banco y día de registro en Bogotá. Durante la observación, **Listos** cuenta las propuestas exactas. El botón **Revisar manualmente** abre el mismo listado sin programar un lote.
- El lote de Santander del 4 de diciembre de 2026 finalizó con 20 pagos evaluados. Siete esperaban comprobante y 13 requerían revisión por cambios previos del pago. Se comprobó el modo manual y el reproceso desde Pedidos, y la existencia de 33 avisos bancarios importados para el 3 y 4 de diciembre. La auditoría de producción registró cero confirmaciones automáticas desde el despliegue.
- En la línea del piloto todavía no había imágenes directas con el pie de foto acordado. Queda pendiente cruzar comprobantes reales de domiciliarios con sus abonos antes de evaluar cualquier activación automática.

## Reapertura de pagos desverificados

- Aplicar `reopen_unverified_bank_payments.sql` antes de desplegar el backend. Desverificar conserva el mensaje, el hash y la lectura, libera la asociación bancaria anterior y programa una nueva evaluación. La confirmación exige una decisión del cajero.
- En **Revisar transferencia**, el cajero puede seleccionar el aviso bancario o marcar **Revisé el abono en el banco** y verificar con el flujo habitual del POS. Los cambios de importe, banco o pedido conservan el tratamiento administrativo.
- Se reabrieron los 13 pagos de Bancolombia desverificados en el lote de las 21:43 del 4 de diciembre. Tras reutilizar la lectura, nueve mostraron coincidencia exacta, tres quedaron con candidatos para revisar y uno conservó el estado de lectura ilegible. Los 13 quedaron pendientes de confirmación. En producción se comprobó que el pedido `10778` ofrece confirmar el aviso de las 18:01 o verificar manualmente.

## Filtros y confirmación de coincidencias

- Los contadores del lote filtran la lista por coincidencias listas para confirmar, pagos verificados, pendientes o en revisión. La lista conserva la paginación del servidor y el mismo alcance de banco, día de registro y sucursal.
- **Confirmar coincidencias exactas** se ofrece al filtrar por listos. La acción requiere una confirmación del operador y vuelve a cotejar la evidencia visible, los candidatos rivales y la sincronización de Outlook. El check corresponde a `BankPayment.IsVerified`; una alerta tardía o ambigua puede devolver una propuesta a revisión.
- El pedido `10732` tenía asociado un pago de COP 43.000 y una imagen de COP 28.000 del 27 de noviembre. Se confirmó que la imagen no correspondía a ese pago. El diálogo muestra ambos importes cuando detecta este caso.

## Detección de comprobantes registrados con retraso

- La fecha y hora de verificación provienen del comprobante y del aviso bancario. La fecha de registro del POS sigue sirviendo para seleccionar el lote y no reemplaza una fecha de operación ausente.
- El pedido `10755` tenía una foto entrante a las 13:56 y un pago registrado a las 16:55 del 4 de diciembre. La ventana anterior de dos horas impedía descubrir la foto aunque ya existía un único aviso bancario de COP 37.000 con operación a las 13:56.
- Tras desplegar `96bbc80c`, el conciliador vinculó automáticamente la foto al pedido `10755`. Leyó COP 37.000 y las 13:56 del 4 de diciembre de 2026, encontró un único aviso con la misma cuenta, importe, fecha y minuto de operación, y dejó el pago listo para confirmar en modo observación. Pasaron las 25 pruebas de conciliación.

## Confirmación automática en Santander

- Configurar `BankReconciliation__Tenants__1__Banks__1__AutomaticFormats__0=direct` para Bancolombia de Santander. La activación inicial se hizo con diez pagos cotejados con avisos del formato directo. Los formatos por llave y QR quedaron inicialmente en observación.
- La confirmación automática exige cuenta de destino, importe, fecha y minuto de operación iguales en el comprobante y el aviso, incluso si ambos traen la misma referencia. Un segundo abono con esos datos impide la confirmación automática.
- La regla quedó activa en producción el 4 de diciembre de 2026. Al procesar los pendientes de Santander, el conciliador confirmó automáticamente el pago del pedido `10755` por COP 37.000 con operación a las 13:56. Se comprobó el check en Pedidos y la auditoría registró la regla `amountMinute` sin usuario. Pasaron las 26 pruebas de conciliación.

## Transferencias por llave en Santander

- Configurar `BankReconciliation__Tenants__1__Banks__1__DestinationKey` con la llave autorizada y agregar `key` a `AutomaticFormats` de la misma cuenta. Los avisos autenticados de los pedidos `10752` y `10772` confirman la cuenta conectada a esa llave.
- La conciliación exige leer la llave en el comprobante, un único abono a la cuenta configurada y el mismo valor, fecha y minuto de operación. Si el comprobante muestra un número de cuenta contradictorio, queda en revisión. Los pagos desverificados siguen requiriendo confirmación del cajero.
- El 4 de diciembre de 2026, los pedidos `10752` y `10772` pasaron a listos para confirmar tras releer los comprobantes de DaviPlata y Nequi. Los avisos coincidieron en COP 34.000 a las 13:35 y COP 22.600 a las 16:27, respectivamente. Ambos pagos conservan la confirmación manual por haber sido desverificados. Pasaron las 35 pruebas de conciliación.

## Conciliación por tandas

- Las etapas evalúan referencia bancaria exacta, mismo minuto, un minuto de diferencia, dos a tres minutos con pagador completo coincidente y cuatro a cinco minutos con la cuenta de origen completa coincidente. Se consumen primero los pares únicos de cada tanda. Los conflictos de una tanda reservan sus pagos y abonos para impedir que se resuelvan con evidencia más débil.
- La configuración por banco usa `StagedMatchingEnabled` y `MaxAutomaticStage`. El piloto histórico se ejecutó en local sin modificar los pagos ya verificados. `AutomaticFormats` conserva los formatos habilitados. La desverificación habitual conserva el requisito de una nueva decisión y los abonos agrupados quedan pendientes de soportar varias asignaciones auditadas.

| Fecha | Pagos | Comprobantes leídos | Avisos reconocidos | Mismo minuto | Adicionales por nuevas reglas |
| --- | ---: | ---: | ---: | ---: | ---: |
| 28/11/2026 | 25 | 15 | 22 | 11 | 0 |
| 29/11/2026 | 41 | 23 | 32 | 10 | 0 |

- Se usaron comprobantes de chats con una sola imagen elegible y avisos de Outlook. Los 66 pagos ya estaban verificados. El estado previo del POS se usó para seleccionar la muestra, sin tomarlo como comprobación independiente de cada vínculo.
- Se verificó la diferencia de un minuto con el caso real `10730` del 4 de diciembre. El comprobante de COP 27.000 indica 12:05 y el aviso bancario 12:06, con el mismo destino y sin otro pago compatible en la jornada. El motor lo clasificó como `amountOneMinute` sin cambiar el pago real.
- En los 54 avisos del fin de semana no apareció una referencia comparable ni una cuenta de origen completa. Las pruebas automatizadas cubren las etapas que dependen de esos datos y los conflictos por importes repetidos.

## Reproceso exacto, QR y fotos de domiciliarios

- En Pedidos, **Reprocesar exactas** vuelve a cotejar los pagos desverificados que quedaron listos. La acción de Admin y Superadmin conserva el identificador del usuario en la auditoría. Si cambia el abono o aparece una coincidencia ambigua, el trabajador conserva la revisión.
- El formato QR de Santander usa el código de comercio `0080372808`. Debe aparecer en el comprobante y en el aviso autenticado de Bancolombia para la cuenta configurada. Se conserva la comprobación de valor, fecha, minuto y unicidad. La sincronización relee los avisos QR recientes que ya están en el POS con el código pendiente, sin importar duplicados. Usa el listado de la carpeta existente de Outlook. [Microsoft Graph](https://learn.microsoft.com/en-us/graph/api/mailfolder-list-messages?view=graph-rest-1.0)
- Si falta el comprobante del cliente, el POS busca fotos en los chats habilitados de los domiciliarios asignados. Para una foto con el número en otro mensaje exige el turno correspondiente y un vínculo único por respuesta citada o cercanía. Una foto sin número ni asociación fiable se muestra para revisión en el chat del domiciliario.
- En producción se activaron el QR y la tolerancia de un minuto únicamente en Bancolombia de Santander. La sincronización recuperó los códigos de los nueve avisos QR de los días 3 y 4 de diciembre. Pedidos mostró el reproceso de las 12 coincidencias exactas desverificadas del 4 de diciembre. Se conservaron los estados de esos pagos. En los chats disponibles de domiciliarios durante sus turnos no se encontraron fotos que completaran los otros cinco pedidos. Pasaron las 51 pruebas de conciliación.

## Abonos sin asignar y verificación manual

- En la lupa, el POS ofrece los abonos libres de la cuenta y del importe exacto del pago. Para consultarlos usa la fecha del registro y, si el comprobante coincide en importe, su fecha de operación. La hora del registro no interviene en la conciliación automática.
- Cada botón **Asignar y verificar** registra el abono y marca el pago como verificado en la misma transacción. Puede hacerse sin un mensaje vinculado. La auditoría identifica al usuario y la restricción de un solo vínculo impide reutilizar el abono en otro pedido.
- **Abonos sin asignar** en el modo de verificación de Pedidos muestra todos los abonos libres del banco y la fecha de operación seleccionados. Al desverificar, el abono vuelve a estar disponible. Si llega después la foto, el POS todavía puede vincularla.
