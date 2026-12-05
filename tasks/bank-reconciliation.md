# Conciliación bancaria de Señor Arroz

## Piloto de Santander

- [x] Reconocer transferencias directas, pagos por llave y QR en las alertas de Outlook.
- [x] Proponer comprobantes de conversaciones vinculadas cuando haya una sola imagen entrante y un solo pago bancario reciente. La búsqueda considera dos horas alrededor del registro del pago. Cuando hay más de una opción, el cajero selecciona la imagen desde el chat.
- [x] Ofrecer candidatos por importe en **Verificar transferencias**. El nombre ordena sugerencias. La fecha y el minuto corresponden a la operación.
- [x] Registrar una sola decisión por abono con auditoría. Mantener en revisión los anticipos, las liquidaciones de aplicaciones y los pagos con evidencia en conflicto.
- [ ] Validar el buzón y la carpeta reales con consentimiento de Microsoft Graph. Confirmar qué encabezados devuelve Outlook.com en el buzón.
- [x] Cruzar el 3 de diciembre de 2026 los chats de Santander con las alertas de Outlook en modo observación.
- [ ] Validar el lector visual del backend con una credencial funcional de OpenAI. El servicio devolvió HTTP 401 y la reproducción usó OCR local.
- [ ] Medir los aciertos y los casos pendientes durante la operación del piloto.
- [ ] Solicitar aprobación para aplicar el SQL y habilitar cualquier operación en producción.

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

4. Para validar solo el correo, configurar `OutlookSyncEnabled=true` y `Enabled=false` para el piloto. En una sesión de Superadmin, llamar `POST /api/bankpayments/reconciliation/outlook/connect` y completar el consentimiento en la URL retornada. El callback verifica el buzón y la carpeta antes de guardar el token protegido.
5. Para Santander, habilitar solo el banco Bancolombia de esa sede, ID 1 en el POS actual. La regla de valor y minuto exige una cuenta de destino legible que coincida con la del correo y la del pago. Mantener vacía la lista `BankReconciliation__Tenants__1__Banks__1__AutomaticFormats` durante la observación. Los formatos configurables después de la validación son `direct`, `key` y `qr`. El backend espera a que la sincronización de Outlook esté al día antes de escribir una verificación automática.

Las credenciales y las imágenes permanecen fuera de Git. El piloto usa los chats y el correo. La importación del extracto corresponde al cuadre final de una segunda entrega.


## Primer abono del piloto de Santander

- El 4 de diciembre de 2026, el comprobante del pedido `10778` y el aviso original de Bancolombia indicaron COP 69.000 a las 18:01 en la misma cuenta. Outlook recibió el aviso a las 18:02. La prueba local reprodujo el formato y aceptó 18:01 frente a 18:01. El comparador descartó 18:02 frente a 18:01.
- Outlook recibió el original con DKIM y DMARC aprobados para el dominio de Bancolombia. Cloudflare recibió la redirección a las 18:02:33 y la rechazó antes de ejecutar el Worker por fallo de DMARC y DKIM, aunque ARC pasó. La copia disponible en Outlook contiene enlaces reescritos y su cuerpo ya difiere del hash DKIM original.
- El aviso quedó sin registrar en el POS. El pedido siguió a la espera de alerta, con la verificación en manos del cajero. Para conservar Outlook como buzón de origen, queda pendiente habilitar el acceso directo por Microsoft Graph.
- Se retiraron la redirección, la ruta, el subdominio, el Worker y su integración en la API. Se conserva el piloto de Santander en modo observación para la conexión por Microsoft Graph.

## Diagnóstico de autorización

- Outlook del piloto usa una cuenta personal. El backend pide el consentimiento delegado `Mail.Read`, `User.Read` y `offline_access`. `Mail.Read` cubre el buzón y la configuración del piloto acota la lectura a la carpeta elegida.
- El registro inicial devolvía `AADSTS16000` porque la cuenta personal no tenía un directorio propio. Se creó el directorio y ahora está registrada la aplicación Web **Señor Arroz - Conciliación Santander** para cuentas personales, con `Mail.Read` y `User.Read` delegados. El consentimiento y la validación del buzón siguen pendientes.
- Para el backend público actual de Railway, la redirección Web que debe registrarse en Microsoft Entra es `https://senorarrozapi.up.railway.app/api/bankpayments/reconciliation/outlook/callback` si el piloto se sirve desde ese entorno. El consentimiento se inicia cuando la ruta esté desplegada y la aplicación esté configurada.
- Prueba del 4 de diciembre de 2026. La credencial configurada como `OPENAI_API_KEY` en el servicio `SenorArroz` devolvió `401 invalid_api_key` al consultar el modelo `gpt-6.1-terra`. La corrección es reemplazar la variable de servidor con una clave activa del proyecto de OpenAI que se usará para el piloto y validar `POST /v1/chat/completions` con un comprobante sintético.
