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
BankReconciliation__Model
BankReconciliation__Tenants__1__Enabled
BankReconciliation__Tenants__1__MailboxAddress
BankReconciliation__Tenants__1__FolderId
BankReconciliation__Tenants__1__ClientState
BankReconciliation__Tenants__1__SyncFromUtc
BankReconciliation__Tenants__1__Banks__1__LastFour
Integrations__EncryptionKey
OPENAI_API_KEY
```

Usar un `ClientState` aleatorio de al menos 32 caracteres. `LastFour` recibe los últimos cuatro dígitos de la cuenta real asignada a ese banco del POS. Si varias sedes usan una misma cuenta física, usar el mismo destino en su configuración. Si dos cuentas distintas terminan en los mismos cuatro dígitos, mantenerlas fuera del piloto hasta disponer de un dato que las distinga.

4. En una sesión de Superadmin del entorno de desarrollo, llamar `POST /api/bankpayments/reconciliation/outlook/connect` y completar el consentimiento en la URL retornada. El callback verifica el buzón y la carpeta antes de guardar el token protegido.
5. Para Santander, habilitar solo el banco Bancolombia de esa sede, ID 1 en el POS actual. La regla de valor y minuto exige una cuenta de destino legible que coincida con la del correo y la del pago. Mantener vacía la lista `BankReconciliation__Tenants__1__Banks__1__AutomaticFormats` durante la observación. Los formatos configurables después de la validación son `direct`, `key` y `qr`. El backend espera a que la sincronización de Outlook esté al día antes de escribir una verificación automática.

Las credenciales y las imágenes permanecen fuera de Git. El piloto usa los chats y el correo. La importación del extracto corresponde al cuadre final de una segunda entrega.


## Entrada de correo por Cloudflare

El Worker en `ops/bank-alert-email-worker` recibe correo en una dirección exclusiva del piloto. Solo entrega al backend avisos reconocibles de abono con DKIM y DMARC alineados con el remitente de Bancolombia en el primer resultado de autenticación agregado por el MX de Cloudflare. El endpoint usa un secreto por tenant y el mismo parser y registro de alertas que Graph. La entrada de Cloudflare opera en modo observación, incluso si una cuenta conserva formatos automáticos configurados.

Validación local del 4 de diciembre de 2026. La API compiló, las cuatro pruebas del Worker pasaron y Wrangler generó el paquete en modo de prueba. Las 20 pruebas aisladas de conciliación pasaron con PostgreSQL, incluido el reenvío duplicado que produce una sola alerta y deja el pago en observación. El proyecto completo de pruebas encuentra un error interno de Roslyn 9.0.304. Falta probar la redirección con una alerta real una vez autorizado el despliegue.

Al aprobar la publicación del piloto:

1. Habilitar Email Routing en un subdominio exclusivo y configurar una única dirección hacia el Worker. Usar `npm ci`, `npm test` y `npx wrangler@4.171.0 deploy --dry-run` para verificar el artefacto antes del despliegue.
2. Configurar `BANK_ALERT_RECIPIENT` y `BANK_ALERT_ENDPOINT` en el Worker. La URL HTTPS termina en `/api/bankpayments/reconciliation/cloudflare/receive/1`. Generar un secreto aleatorio de 32 bytes y guardar el mismo valor en `BANK_ALERT_TOKEN` del Worker y `BankReconciliation__Tenants__1__CloudflareIngressToken` del backend. Este último selecciona Cloudflare como fuente del tenant.
3. En Outlook, usar **Redirigir a** con el remitente de Bancolombia y las frases positivas de aviso de abono en el cuerpo. Verificar una alerta de cada formato disponible y comprobar que los códigos de seguridad queden fuera de la regla. El correo original sigue llegando al buzón. [Reglas de Outlook](https://support.microsoft.com/es-es/outlook/mail/use-rules-to-automatically-forward-messages) · [Cloudflare Email Routing](https://developers.cloudflare.com/email-service/configuration/email-routing-addresses/)
4. Comparar los avisos que llegaron al POS con los originales del buzón. La aceptación depende de que Outlook conserve una firma DKIM válida y de que los resultados reales de Cloudflare incluyan los datos de dominio esperados. Dejar en revisión los pagos cuya alerta falte.

## Diagnóstico de autorización

- Outlook del piloto usa una cuenta personal. El backend pide el consentimiento delegado `Mail.Read`, `User.Read` y `offline_access`. `Mail.Read` cubre el buzón y la configuración del piloto acota la lectura a la carpeta elegida.
- Para el backend público actual de Railway, la redirección Web que debe registrarse en Microsoft Entra es `https://senorarrozapi.up.railway.app/api/bankpayments/reconciliation/outlook/callback` si el piloto se sirve desde ese entorno. El consentimiento se inicia cuando la ruta esté desplegada y la aplicación esté configurada.
- Prueba del 4 de diciembre de 2026. La credencial configurada como `OPENAI_API_KEY` en el servicio `SenorArroz` devolvió `401 invalid_api_key` al consultar el modelo `gpt-6.1-terra`. La corrección es reemplazar la variable de servidor con una clave activa del proyecto de OpenAI que se usará para el piloto y validar `POST /v1/chat/completions` con un comprobante sintético.
