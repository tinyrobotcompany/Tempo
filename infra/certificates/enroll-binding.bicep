// Cutover C2, last step: serves the enroll name over SNI with the managed certificate.
// A separate module because one template cannot declare the binding twice (design 2.5).
param siteName string
param hostName string
param thumbprint string

resource site 'Microsoft.Web/sites@2024-04-01' existing = {
  name: siteName
}
resource binding 'Microsoft.Web/sites/hostNameBindings@2024-04-01' = {
  parent: site
  name: hostName
  properties: { siteName: siteName, hostNameType: 'Verified', sslState: 'SniEnabled', thumbprint: thumbprint }
}
