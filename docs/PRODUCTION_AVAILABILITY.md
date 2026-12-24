# Comprobación externa de disponibilidad

`node scripts/check-production-health.mjs` realiza cinco GET a `/health/ready`,
con timeout de cinco segundos y separación de dos segundos. Devuelve exit 1 si
al menos dos muestras fallan, incluso si la última responde bien. Un fallo
aislado se conserva en el resultado sin declarar incidente. No sigue redirects.

Cada línea JSON registra hora UTC, duración, estado y request ID. No imprime
cuerpos ni requiere tokens. Puede ejecutarse contra otro endpoint de salud:

```sh
node scripts/check-production-health.mjs https://example.com/health/ready
node --test scripts/check-production-health.test.mjs
```

El workflow `Production availability` ejecuta las pruebas en PRs pertinentes y,
una vez integrado en la rama por defecto, programa comprobaciones cada cinco
minutos. También admite ejecución manual. GitHub puede retrasar o perder
ejecuciones programadas: esto no garantiza un tiempo máximo de detección.
Verificar las notificaciones de Actions y su entrega; un job fallido no implica
que una alerta haya llegado al responsable. Usar un monitor externo dedicado
con canal verificado cuando se necesite guardia operativa.

No hay credenciales de Railway, permisos de escritura ni recuperación automática.
No ejecutar el flujo comercial para comprobar disponibilidad: solo GET de salud.

Ante fallos repetidos:

1. Conservar horas UTC y request IDs antes de la expiración de logs.
2. Comparar HTTP del edge con logs de aplicación, CPU, memoria y conexiones de BD.
   `Online` por sí solo no demuestra que el dominio público sea accesible.
3. Distinguir timeouts de conexión TCP (edge) de errores HTTP del handler y de BD.
4. Si el reinicio no recupera y es necesario reemplazar la instancia, redesplegar
   la misma versión autorizada y verificar tanto sondas como tráfico real.
5. Pedir al proveedor causa raíz de red/host y observaciones de healthcheck cuando
   la telemetría de la aplicación no explique la falla. Conservar el expediente
   privado: no publicar IDs internos ni datos de producción en issues o PRs públicos.

La documentación actual de [Railway healthchecks](https://docs.railway.com/deployments/healthchecks)
describe comprobaciones continuas. La sonda externa complementa esa señal con
la ruta pública que usa el cliente. No añadir réplicas sin revisar SignalR y
la coordinación de los procesos en segundo plano.

Migración BD: no aplica. Este cambio no modifica la aplicación desplegada.
