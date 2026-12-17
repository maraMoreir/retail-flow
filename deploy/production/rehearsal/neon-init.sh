#!/bin/sh
# What a new Neon project gives you: an owner that can create roles and databases but is
# neither superuser nor BYPASSRLS, its database, and a role and database for Keycloak.
set -eu
owner_pw="$(cat /run/secrets/neon_owner_password)"
kc_pw="$(cat /run/secrets/keycloak_db_password)"
psql -v ON_ERROR_STOP=1 -U postgres -v owner="$NEON_OWNER" -v owner_pw="$owner_pw" \
     -v kc="$NEON_KEYCLOAK_USER" -v kc_pw="$kc_pw" -v db="$NEON_DATABASE" <<'SQL'
create role :"owner" login createrole createdb password :'owner_pw';
create database :"db" owner :"owner";
create role :"kc" login password :'kc_pw';
create database keycloak owner :"kc";
SQL
