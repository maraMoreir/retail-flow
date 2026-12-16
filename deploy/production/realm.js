// Writes docker/keycloak/realm-production.json from the development realm (ADR-0040):
// the same roles, clients and mappers, without the demo people and their passwords, and
// with HTTPS required outside the private network. Run it after changing the dev realm;
// RealmProductionTests fails while the two disagree.
//
//   node deploy/production/realm.js
const fs = require("fs");
const path = require("path");
const root = path.join(__dirname, "..", "..");
const dev = JSON.parse(fs.readFileSync(path.join(root, "docker/keycloak/realm-export.json"), "utf8"));

const production = {
  ...dev,
  sslRequired: "external",
  // Only the service accounts: they carry the clients' roles. People are created in Keycloak.
  users: dev.users.filter(u => u.serviceAccountClientId),
};

fs.writeFileSync(path.join(root, "docker/keycloak/realm-production.json"), JSON.stringify(production, null, 2) + "\n");
console.log("docker/keycloak/realm-production.json written");
