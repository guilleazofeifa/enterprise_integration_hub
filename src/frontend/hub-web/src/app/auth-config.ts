import { LogLevel } from '@azure/msal-browser';

export const authConfig = {
  clientId: '104cdfb3-4a0b-4346-9041-0df431ea4dd8',
  authority: 'https://login.microsoftonline.com/a8488db2-1a5b-405e-9119-e0316128b224',
  redirectUri: 'http://localhost:4200',
  apiBase: 'https://localhost:7144',
  scopes: ['orders.read', 'orders.write', 'customers.read', 'customers.write'].map(
    (s) => `api://enterprise-integration-hub/${s}`,
  ),
  logLevel: LogLevel.Warning,
};
