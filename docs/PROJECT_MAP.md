# Señor Arroz Backend - Project Map

## Google Contacts

`GoogleContactsWorker` exporta clientes activos de una empresa a una cuenta de Google. La tarea comienza a las 03:00 de Colombia o al recuperar el servicio. Compara todos los celulares activos de `CustomerPhone` con todas las páginas de la agenda. Si alguno coincide, conserva el contacto de Google intacto. Para contactos nuevos envía nombre, celulares y la etiqueta del barrio de la dirección principal cuando existe. Nunca importa contactos ni actualiza o elimina registros de Google.

1. Aplicar `add_google_contacts_export.sql`. Habilitar People API y configurar un cliente OAuth de escritorio en Google Cloud. En modo de prueba externo, el acceso a contactos expira a los siete días.
2. Ejecutar `scripts/Connect-GoogleContacts.ps1` con PowerShell 7 en Windows, indicando `-ClientJson` y `-Account`. Abrir el enlace generado y autorizar la cuenta del restaurante. El script valida el correo y guarda las variables cifradas con DPAPI fuera del repositorio.
3. Configurar como secretos de la API los valores de `GoogleContacts__Account`, `GoogleContacts__ClientId`, `GoogleContacts__ClientSecret` y `GoogleContacts__RefreshToken`. Indicar `GoogleContacts__TenantId` y activar `GoogleContacts__Enabled`. La simulación inicial se ejecuta al arrancar con `GoogleContacts__DryRun=true` y solo guarda totales en `google_contacts_run`.
4. Revisar la simulación antes de habilitar las altas con `GoogleContacts__DryRun=false`. Ajustar `GoogleContacts__DailyLimit` según el volumen real. El valor inicial es 100 altas diarias. Para suspender la tarea, desactivar `GoogleContacts__Enabled`.

Este mapa existe para que Codex encuentre rápido dónde modificar sin escanear todo el repositorio.

## Modelo de clientes vigente durante la transición

El cliente pertenece al tenant y conserva una sucursal de origen legacy. La identidad se resuelve en `CustomerPhone`; las condiciones de servicio de una dirección se resuelven en `AddressBranch`. Storefront, WhatsApp y POS deben compartir estos servicios y no consultar `Phone1/Phone2 + BranchId` como autoridad.

Scripts de despliegue y consolidación: `SenorArroz.Infrastructure/Scripts/customer_tenant_01_additive_schema.sql` hasta `customer_tenant_08_enable_constraints.sql`.

## Tipo de repo

Backend principal de Señor Arroz.

Stack esperado:

- C# / ASP.NET Core
- Clean Architecture
- MediatR / CQRS
- Entity Framework Core
- PostgreSQL

## Capas principales

### `SenorArroz.API`

Responsable de:

- Controllers HTTP
- Middlewares
- Autenticación/autorización
- Configuración de servicios
- Entrada/salida hacia clientes web, móvil y agente de impresión

Buscar aquí cuando el cambio sea de:

- Endpoint nuevo
- Ruta HTTP
- Validación de request a nivel API
- Configuración de Swagger, CORS, JWT, SignalR o DI de API

### `SenorArroz.Application`

Responsable de:

- Commands
- Queries
- Handlers
- DTOs
- Interfaces de aplicación
- Reglas de caso de uso
- Mappings

Buscar aquí cuando el cambio sea de:

- Flujo de negocio
- Crear/actualizar/listar entidades
- Validaciones de aplicación
- Respuesta que consume frontend o app móvil

Convención esperada:

```text
SenorArroz.Application/Features/{Feature}/Commands
SenorArroz.Application/Features/{Feature}/Queries
SenorArroz.Application/Features/{Feature}/DTOs
```

### `SenorArroz.Domain`

Responsable de:

- Entidades
- Enums
- Interfaces de repositorios
- Excepciones de dominio
- Reglas puras del negocio

Buscar aquí cuando el cambio sea de:

- Nueva entidad
- Nuevo enum
- Relación de dominio
- Contrato de repositorio

### `SenorArroz.Infrastructure`

Responsable de:

- `ApplicationDbContext`
- Configuraciones EF Core
- Repositorios
- Servicios externos
- Migraciones
- Persistencia PostgreSQL

Buscar aquí cuando el cambio sea de:

- Query SQL/EF
- Include/proyección/filtros
- Migración
- Configuración de tabla/índices
- Implementación de repositorio

## Puntos de entrada frecuentes

### Base de datos

- DbContext: `SenorArroz.Infrastructure/Data/ApplicationDbContext.cs`
- Configuraciones EF: `SenorArroz.Infrastructure/Data/Configurations`
- Repositorios: `SenorArroz.Infrastructure/Repositories`
- Interfaces de repositorio: `SenorArroz.Domain/Interfaces/Repositories`

### Pedidos

Buscar primero:

- `SenorArroz.Application/Features/Orders`
- `SenorArroz.Domain/Entities/Order.cs`
- `SenorArroz.Domain/Entities/OrderDetail.cs`
- `SenorArroz.Infrastructure/Repositories/OrderRepository.cs`
- Controllers relacionados con orders en `SenorArroz.API`

Cambios típicos:

- Estados de pedido
- Filtros de búsqueda
- Cocina
- Domicilios
- Historial
- Reservas
- Impresión de comandas/facturas

### Clientes y direcciones

Buscar primero:

- `SenorArroz.Application/Features/Customers`
- `SenorArroz.Domain/Entities/Customer.cs`
- `SenorArroz.Domain/Entities/Address.cs`
- `SenorArroz.Domain/Entities/Neighborhood.cs`
- `SenorArroz.Infrastructure/Repositories/CustomerRepository.cs`

### Sucursales

Buscar primero:

- `Branch`
- `BranchPrintSettings`
- `BranchInformalLoan`
- `BranchInformalLoanPayment`
- `BranchInformalLoanExemptOrder`
- `BranchInformalLoan.BankId` identifica opcionalmente el banco de origen; el filtro reutilizable está en `Features/CashRegister/Helpers/BranchInformalLoanFilter.cs`.

La sucursal hoy es el aislamiento operativo principal. En la migración SaaS, la sucursal debe quedar debajo de un tenant.

Contexto operativo actual de sucursal:

- `IBranchContext` resuelve la sucursal efectiva sin cambiar `ICurrentUser.BranchId`, que sigue representando el claim del JWT.
- Superadmin selecciona la sucursal mediante `X-Branch-Id`; los demás roles siempre quedan limitados al claim.
- `GET /api/Branches/options` alimenta el selector global sin paginación ni estadísticas.
- `BranchScopeActionFilter` rechaza valores explícitos de ruta, query o body que contradigan el contexto.
- Productos, categorías y documentos corporativos permanecen compartidos en esta fase.
- El dashboard puede omitir el header exclusivamente para lecturas agregadas.
- `Branch.IsActive` controla si una sede participa en la web pública. La columna se instala con `SenorArroz.Infrastructure/Scripts/add_branch_active_storefront.sql`.

### Web pública, OTP y pedidos directos

Buscar primero:

- `SenorArroz.API/Controllers/PublicStorefrontController.cs`
- `SenorArroz.API/Controllers/PublicCustomerAuthController.cs`
- `SenorArroz.API/Services/StorefrontCustomerAuthService.cs`
- `SenorArroz.Infrastructure/Services/GoogleRoutesDrivingMetricsService.cs`
- `SenorArroz.Infrastructure/Services/AddressResolutionServices.cs`
- `SenorArroz.API/Controllers/WompiIntegrationsController.cs`
- `SenorArroz.API/Controllers/WompiWebhooksController.cs`
- `SenorArroz.Infrastructure/Integrations/WompiPaymentService.cs`
- `SenorArroz.Infrastructure/Services/PaymentNotificationOutboxWorker.cs`

Endpoints protegidos con credenciales exclusivas del BFF (`X-Storefront-Key-Id` y `X-Storefront-Key`):

- `GET /api/public/storefront/catalog`: catálogo compartido agrupado en `riceGroups`, `comboGroups`, `beverageGroups` y `additionGroups`. Cada grupo usa la ficha comercial y contiene opciones ordenadas con el `ProductId` real; expone las sucursales activas que tengan coordenadas y teléfono principal, incluyendo dirección, ubicación, horario semanal y enlace de contacto por WhatsApp, pero no inventario exacto ni promociones sin sucursal.
- `GET /api/public/storefront/branches/availability`: consulta sin caché si cada sede pública está abierta y cuenta con un usuario técnico activo para recibir pedidos web.
- `POST /api/public/storefront/address-preview`: geocodifica una dirección o lugar conocido dentro de las ciudades habilitadas para mostrar un mapa de confirmación sin exponer credenciales de Google al navegador.
- `POST /api/public/storefront/coverage-preview`: valida una ubicación confirmada y devuelve distancia, tiempo, cobertura dual y tarifa estimada desde cada sucursal sin exigir carrito ni datos del cliente.
- `POST /api/public/customer-auth/request-code`: crea un desafío temporal y envía `customers_web_authentication` por el WhatsApp autenticador configurado.
- `POST /api/public/customer-auth/verify-code`: consume el OTP y crea una sesión opaca; solo entonces devuelve nombre y direcciones cuando existe una coincidencia única.
- `GET /api/public/customer-auth/session`: recupera el estado mínimo del cliente desde el token de sesión enviado exclusivamente por el BFF.
- `POST /api/public/storefront/delivery-quote`: cotiza domicilio o recogida y revalida carrito, horario y promoción. Una dirección guardada exige sesión verificada y conserva su tarifa histórica.
- `POST /api/public/storefront/orders`: vuelve a cotizar y crea un pedido idempotente con cliente, dirección, sucursal y totales resueltos en servidor.
- `GET /api/public/storefront/orders/{id}/payment-status`: consulta el intento de pago del cliente autenticado.
- `POST /api/public/storefront/orders/{id}/payments/wompi/transactions/{transactionId}`: sincroniza el resultado devuelto por el widget sin sustituir al webhook firmado.
- `POST /api/public/storefront/orders/{id}/payments/wompi/retry`: crea o reutiliza un intento vigente mientras el pedido siga esperando pago.
- `GET|PUT /api/branches/{branchId}/payment-integrations/wompi`: consulta y configura proveedor, ambiente, App financiera y credenciales cifradas.
- `POST /api/integrations/wompi/webhooks/{environment}`: recibe eventos públicos firmados de Sandbox o Producción.

Seguridad y operación:

- `SenorArroz.API/Security/StorefrontApiKeyAuthentication.cs` valida identificador y hash de clave en tiempo constante.
- Las cotizaciones admiten cuerpos de hasta 32 KB, 60 solicitudes por minuto y ocho ejecuciones concurrentes por instancia, con valores configurables.
- Geocodificación y rutas válidas se cachean cinco minutos. Precio, estado, disponibilidad y promociones siempre se consultan nuevamente.
- Los contactos manuales de la landing se dirigen a `Branch.Phone1`, con respaldo en `Branch.Phone2`. Los OTP usan exclusivamente la configuración de WhatsApp de la sucursal autenticadora.
- El storefront permanece single-tenant hasta completar el aislamiento real de las consultas globales.
- `product_category.storefront_role` decide explícitamente qué puede publicarse. `hidden`, categorías desconocidas, productos inactivos y productos agotados no pueden incorporarse a una cotización.
- `product.storefront_variant_label` y `product.storefront_sort_order` controlan la presentación y el orden web sin inferir información desde el nombre del producto.

### WhatsApp Flow comercial central

Buscar primero:

- `SenorArroz.API/Controllers/WhatsAppFlowsController.cs`
- `SenorArroz.API/Controllers/TenantWhatsAppSettingsController.cs`
- `SenorArroz.API/Services/WhatsAppCommerceFlowService.cs`
- `SenorArroz.API/Services/StorefrontRecommendationSelector.cs`
- `SenorArroz.API/Services/StorefrontCommerceService.cs`
- `SenorArroz.API/Services/WhatsAppFlowImageService.cs`
- `SenorArroz.API/Services/WhatsAppCommerceOutboxWorker.cs`
- `SenorArroz.Infrastructure/WhatsApp/WhatsAppFlowCrypto.cs`
- `SenorArroz.Infrastructure/Scripts/add_whatsapp_tenant_flow.sql`
- `SenorArroz.Infrastructure/Scripts/add_whatsapp_commerce_session_tokens.sql`
- `docs/WHATSAPP_STOREFRONT_FLOW.md`

El canal central opera dentro del tenant persistido en `WhatsAppChannelSetting`, asigna sucursal al cotizar o elegir recogida y llama directamente al motor del storefront. En producción actual esa configuración pertenece explícitamente al Tenant 1. `POST /api/whatsapp/flows/{channelPublicId}/data-exchange` usa el protocolo cifrado de Meta; nunca se consume el BFF ni se hace HTTP contra el mismo backend.

### Usuarios y autenticación

Buscar primero:

- `User`
- `RefreshToken`
- `PasswordResetToken`
- `UserDeviceToken`
- Servicios JWT/Auth en API/Application/Infrastructure

Regla importante:

- El usuario autenticado debe aportar contexto de rol, sucursal y, en el futuro, tenant.

### Productos y categorías

Buscar primero:

- `Product`
- `ProductCategory`
- `LoyaltyCycleStep`

### Pagos y bancos

Buscar primero:

- `Bank`
- `BankPayment`
- `BankTransfer`
- `App`
- `AppPayment`
- `ReservationDeposit`
- `CashRegisterClosure`
- `CashClosureBankReconciliation`
- `CashClosureInformalLoan`
- `CashVaultMovement`

Regla importante:

- Los pagos por apps pueden quedar retenidos antes de liberarse hacia bancos.

### Gastos y proveedores

Buscar primero:

- `Expense`
- `ExpenseHeader`
- `ExpenseDetail`
- `ExpenseCategory`
- `ExpenseBankPayment`
- `ExpenseMenuTarget`
- `Supplier`
- `SupplierExpense`

### Domiciliarios y rutas

Buscar primero:

- `DeliverymanAdvance`
- `DeliverymanDayState`
- `DeliverymanLocation`
- `DeliveryRoute`
- `DeliveryRouteStop`
- `DeliveryRoutingPlan`
- `DeliveryRouteProposal`
- `DeliveryRouteProposalStop`

Enrutador dinámico V1:

- API: `SenorArroz.API/Controllers/DeliveryRoutingController.cs`
- Orquestación: `SenorArroz.Application/Features/DeliveryRouting`
- Matriz local y solver: `SenorArroz.Infrastructure/Services/ApproximateRoutingCostMatrixProvider.cs` y `OrToolsDeliveryRouteOptimizer.cs`
- Esquema: `SenorArroz.Infrastructure/Scripts/add_delivery_routing_v1.sql`

### Impresión POS

Buscar primero:

- `BranchPrintSettings`
- `PrintJob`
- Endpoints `print-agent` / `print-jobs`
- Contrato con `senorArrozPrintAgent`

## Reglas para Codex

Antes de modificar:

1. Leer `AGENTS.md`.
2. Leer este mapa.
3. Leer `docs/DATABASE_MAP.md` si toca entidades, EF o migraciones.
4. Leer `docs/BUSINESS_RULES.md` si toca pedidos, pagos, cocina, domicilios o impresión.
5. Leer `docs/MULTITENANT_PLAN.md` si toca queries, autenticación, sucursales o datos compartidos.

Evitar:

- Búsqueda global sin contexto.
- Cambios amplios en varias features a la vez.
- Mezclar refactor con cambio funcional.
- Cambiar esquema sin documentarlo.
### Integración Rappi API v2

Buscar primero:

- `SenorArroz.API/Controllers/RappiIntegrationsController.cs`
- `SenorArroz.Infrastructure/Integrations/RappiDeliveryProvider.cs`
- `SenorArroz.Infrastructure/Integrations/RappiOrderProcessor.cs`
- `SenorArroz.Infrastructure/Integrations/RappiIntegrationWorker.cs`
- `SenorArroz.Infrastructure/Integrations/ExternalDeliveryStatusSyncService.cs`
- `SenorArroz.Domain/Entities/IntegrationEntities.cs`
- `SenorArroz.Infrastructure/Data/Configurations/IntegrationConfigurations.cs`
- `SenorArroz.Infrastructure/Scripts/upgrade_rappi_v2_sandbox.sql`
- `docs/RAPPI_INTEGRATION.md`

Frontend:

- `src/components/branches/BranchDeliveryAppsSection.vue`
- `src/views/RappiOrdersView.vue`
- `src/services/MainAPI/integrationApi.ts`
- `src/types/integrations.ts`

## Gestión de pedidos originados para otra sucursal

`OriginBranchId` registra en el servidor la sucursal de trabajo al crear el pedido; no cambia al trasladar al empleado. `BranchId` conserva preparación, inventario, rutas, impresión, venta y cobro. No se duplica el pedido ni se cambia el usuario/tenant/sucursal global. Pedidos antiguos con origen desconocido permanecen NULL y no aparecen como remotos; no reconstruir el origen usando la sucursal actual de TakenBy.

Admin, Cashier y Superadmin del origen pueden gestionar únicamente esos pedidos, manteniendo las restricciones normales de rol/fecha/estado/proveedor. Kitchen y Deliveryman no reciben acceso remoto. La autorización es por recurso y tenant, antes de escribir; no se amplía BranchContext ni el acceso general a usuarios, bancos, caja, liquidaciones o GPS.

- `GET /api/orders/remote-branches`: destinos con pedidos originados aquí, con sampleOrderId autorizado.
- `POST /api/orders/search` con `remoteOnly: true, branchId: destino`: origen derivado del servidor, filtro anterior a conteo/paginación.
- `GET /api/orders/{id}/operation-options`: bancos normales/apps y domiciliarios activos del destino, sin saldos/perfiles.
- `GET /api/orders/{id}/tracking`: solo ruta y jornada actuales del pedido en camino. No devuelve historial ni usa un punto anterior de otra ruta; identifica GPS sin señal reciente.
- `POST /api/orders/{id}/print`: encola exclusivamente en destino; estado consultable por pedido/jobId.

Mutaciones reutilizan endpoints existentes y reciben `X-Order-Id` + `X-Order-Version` del formulario. Son obligatorios al gestionar desde origen. `409 ORDER_VERSION_CONFLICT` exige cerrar y recargar; nunca reintentar con una versión nueva silenciosamente. Transacción y bloqueo ordenado del pedido en PostgreSQL protegen cambios y pagos; ManagementVersion aumenta también en cambios a hijos. La respuesta expone cabeceras de versión. Se registra actor/comando/sucursal de trabajo/destino/versión en entity_audit_log, además de la auditoría monetaria existente. SignalR invalida únicamente grupos administrativos de origen y destino, aislados por tenant. El frontend refresca la lista visible y conserva el filtro/pestaña; no carga GPS hasta abrir seguimiento.

**Despliegue manual posterior a revisión:** aplicar primero `SenorArroz.Infrastructure/Scripts/add_remote_order_management.sql` con cuenta de mantenimiento; después backend y frontend. SQL aditivo/idempotente, sin backfill, sin migraciones EF. No se ejecuta desde CI ni se modifica producción en esta rama. Cobrar desde origen no traslada dinero entre cajas: el registro pertenece al destino; transferencias físicas entre sedes continúan por los procesos existentes.


## WhatsApp: etapas 0/1 y worker separado

- Arranque compartido API/worker: SenorArroz.API/Hosting/ApiHost.cs y WhatsAppProcessingRegistration.cs. Program.cs mantiene el punto de entrada de la API.
- Ejecutable independiente: SenorArroz.WhatsApp.Worker; imagen: Dockerfile.whatsapp-worker. El worker solo expone salud y no registra endpoints de negocio.
- Entrada HTTP valida y persiste: WhatsAppController. Procesamiento extraído: WhatsAppWebhookProcessor. Cola/consumidor: WhatsAppProcessingStore y WhatsAppWebhookWorker.
- Señales durables-first: WhatsAppDatabaseSignal. Eventos hacia la API: WhatsAppNotificationService y WhatsAppRealtimeRelay. Herramientas comerciales internas: WhatsAppBusinessGateway.
- Contratos, matriz, configuración y límites de la entrega: docs/WHATSAPP_PROCESSING_STAGE01.md. Plan transversal: tasks/WHATSAPP-CHAT-ORDERS-WORKER.md en la rama homónima del frontend.

- Operaciones manuales compartidas y transporte durable: `WhatsAppManualOperations` / `WhatsAppManualWorkQueue`. `GET /api/whatsapp/operations/{id}` entrega el resultado al actor autorizado. El frontend resuelve aceptación 202 y resultado con `src/helpers/whatsappOperation.ts`. Métricas/retención: `WhatsAppProcessingMaintenance`.
- Línea base repetible en solo lectura: `SenorArroz.Infrastructure/Scripts/inspect_whatsapp_processing_baseline.sql`, mediante la conexión interactiva habitual desde Bash con `railway connect MainDatabase`. Evidencia agregada en `artifacts/whatsapp-stage01/`.


## WhatsApp: coexistencia y atención multiasesor (etapas 2/3)

- Contratos, configuración y pendientes externos: `docs/WHATSAPP_COEXISTENCE_ATTENTION.md`.
- Conexión guiada: `Controllers/WhatsAppCoexistenceController.cs`, `Services/WhatsAppCoexistenceClient.cs` en API.
- Ecos, contactos, historial y desconexión: `Services/WhatsAppWebhookProcessor.Coexistence.cs`; ingreso particionado en `WhatsAppWebhookEnvelope`.
- Atención versionada y plantillas por conversación: `Controllers/WhatsAppController.Attention.cs`, `WhatsAppAttentionService`, `Services/WhatsAppManualOperations.Templates.cs`.
- SQL previo al código: `SenorArroz.Infrastructure/Scripts/add_whatsapp_coexistence_attention.sql`. Sin despliegue ni activación implícitos.


## WhatsApp: borrador compartido y editor, etapas 4–5 locales

- Contrato y decisiones: `docs/WHATSAPP_SHARED_DRAFT_EDITOR.md`.
- Endpoints: `SenorArroz.API/Controllers/WhatsAppController.CommercialDraft.cs`.
- Sesión e identidad comercial: `WhatsAppCommercialDraft`; elegibilidad reutilizada: `OrderBenefitEligibility`.
- Motor de creación: `CreateOrderHandler`; Flow e IA comparten sesión, revisión y vínculo comercial.
- Esquema: `add_whatsapp_shared_draft.sql`. Pruebas de concurrencia y destino: `WhatsAppStage45PostgreSqlTests.cs` y `WhatsAppOperationalBranchTests.CommercialDraft.cs`.
## WhatsApp: paginación y validación local, etapa 6

- Bandeja con cursor y proyección autorizada: `SenorArroz.API/Controllers/WhatsAppController.Inbox.cs` y `WhatsAppConversationMapper.Projection`.
- Índices: `SenorArroz.Infrastructure/Scripts/add_whatsapp_inbox_pagination.sql`.
- Pruebas: `WhatsAppStage6PostgreSqlTests.cs`, `WhatsAppStage6HttpPostgreSqlTests.cs`. Estado de aceptación y límites: `docs/WHATSAPP_STAGE6_VALIDATION.md`; métricas: `artifacts/whatsapp-stage6/`.
- Revisión sobre copia del laboratorio: `Hosting/WhatsAppLocalReviewRegistration.cs` deshabilita consumidores y transporte externo únicamente mediante flag explícito y guard de entorno/base local. Regresión: `WhatsAppLocalReviewTests.cs`. Frontend real: `scripts/whatsapp_local_review.mjs`, puerto 4182 y proxy a la API 5089; datos y credenciales privados en `.work/coexistence-local/`.
- Su transporte local devuelve recibos `wamid.local.simulation.sent.*` únicamente para texto de la línea ficticia `local-coexistence-review` con token ficticio. Resto de proveedores/líneas bloqueados. `WhatsAppCloudClient` admite errores JSON que no sean objetos; `WhatsAppManualOperations` reutiliza `AsUtc` al comparar mensajes históricos con el último mensaje del cliente.

## Data Gateway

`DataGatewayController` valida consultas estructuradas de vistas diagnostics; `DataGatewayMcpController` publica las tres herramientas. `DataGatewaySecurity` aísla JWT del POS y OAuth; `DataGatewayOAuth` configura OpenIddict/PKCE, y `DataGatewayOAuthController` gestiona registro y consentimiento. `DataGatewayOAuthDbContext` guarda únicamente autorizaciones técnicas en gateway_oauth. SDK, Code Mode y stdio: `tools/data-gateway/`. Operación y migraciones: `docs/DATA_GATEWAY.md`, `docs/DB_READER_PERMISSIONS.md`, `tasks/data-gateway-rollout.md`.

## Faltas y seguimiento
API en `DisciplinaryCasesController`, reglas en `Features/Discipline`, plantilla en `Helpers/DisciplinaryPdf`. La configuración por empresa `Discipline:{tenant}` utiliza `Enabled`, `Preparers:{userId}` y `Signers:{userId}` booleanos. Sin habilitación y permisos explícitos no se accede. Al activar se bloquean remisiones nuevas desde la antigua revisión, sin retirar accesos previos. Solo activar en empresas que usan el RIT El Señor Arroz de 31 de julio de 2026. El catálogo de deberes, prohibiciones y escala respeta el salto 27 a 29. La paginación corresponde al PDF de 62 páginas publicado en Documentos de la empresa. `Provider` y `Model` eligen el proveedor del asistente. Las credenciales siguen en el servidor y la selección manual permanece disponible. No se comparte conversación ni herramientas con el agente de pedidos.

Al confirmar una entrega se conserva el PDF emitido y se genera una copia con la constancia y el plazo comunicado. El portal descarga la copia sin la nota interna. El personal autorizado puede recuperar el original con `?original=true`. En el acta verbal se distinguen los renglones que comienzan por `Pregunta:` y `Respuesta:`. El firmante elige el resultado y el antecedente al decidir y de nuevo si resuelve una impugnación. Se muestran como definitivos solo al cerrar. Estos datos se guardan en el JSON de la actuación, sin migración ni cambios a los PDF históricos.

### Activación gradual

1. Aplicar los tres scripts del [mapa de datos](DATABASE_MAP.md#faltas-y-seguimiento). Configurar el bucket privado `EmployeeLeaves:PrivateBucket` y verificar que impide acceso público. Usar `__` en lugar de `:` en variables de entorno.
2. Configurar `Discipline:{tenant}:Enabled` y permisos solo a administradores autorizados. Asignar `EffectiveFrom` en formato AAAA-MM-DD tras validar la publicación del RIT y `Signatures:{userId}` con nombre y cargo del responsable. Revisar `Employer` o la identidad obtenida de la empresa. El nombre en el PDF identifica al responsable y no constituye firma electrónica certificada. Validar el procedimiento y el calendario de trabajo antes de usar plazos reales.
3. Probar en una empresa de ensayo con `Portal` habilitado y las claves de Data Protection persistentes y compartidas entre réplicas. Usar la línea de autenticación y la verificación personal de [consulta privada](TRACKING_ALERT_EVIDENCE.md). Verificar que el texto de la plantilla de utilidad sea neutro y que el botón apunte a `https://senorarroz.up.railway.app/mi-caso#{{1}}`. El sufijo enviado es `d-{id}`. El enlace omite la identidad y los hechos. Verificar el código y abrir todos los anexos antes de un piloto.
4. Habilitar envío solo al confirmar `Discipline:{tenant}:Template`, `Discipline:{tenant}:Send` y `Discipline:Dispatch`. El firmante solicita cada envío. La cola descarta pendientes de más de cinco minutos. Los envíos inciertos requieren revisión y retiro del acceso antes de renovar. El envío o la validación del código por sí solos no registran la entrega. Al mostrar la apertura vigente en una sesión autenticada, el portal solicita el recibido una sola vez. La API comprueba el PDF, los registros GPS y los anexos, conserva el original y registra la fecha y la copia con constancia. Las decisiones y resoluciones siguen requiriendo confirmación. El acceso dura siete días y, si el plazo es mayor, hasta un día después del vencimiento. La sesión solo vive en memoria durante un máximo de veinte minutos. Mantener la entrega presencial como alternativa.
5. La app de Domicilios solicita la comunicación privada con `includeDiscipline=true` en la bandeja existente. Los clientes anteriores conservan sus formatos. El portal permite solicitar diligencia verbal, responder y controvertir desde el navegador sin una cuenta de domiciliario.
