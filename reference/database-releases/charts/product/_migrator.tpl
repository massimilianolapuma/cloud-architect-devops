{{/* The connection of the migrator and of the application: dict "root" . "secret" <name> */}}
{{- define "product.drEnv" -}}
{{- $v := .root.Values -}}
- {name: DR_BUILD, value: {{ $v.release.build | quote }}}
{{- /* The client verifies the server's certificate, and no certificate has a name with a final dot. */}}
- {name: DR_HOST, value: {{ $v.product.database.host | trimSuffix "." | quote }}}
- {name: DR_DB_CA, value: /db-ca/ca.crt}
- {name: DR_PORT, value: {{ $v.product.database.port | quote }}}
- {name: DR_DB, value: {{ printf "tenant_%s" ($v.id | replace "-" "_") | quote }}}
- name: DR_USER
  valueFrom: {secretKeyRef: {name: {{ .secret }}, key: username}}
- name: DR_PASSWORD
  valueFrom: {secretKeyRef: {name: {{ .secret }}, key: password}}
{{- end -}}
{{/* The same connection for psql, pg_dump and pg_restore, which read these names: dict "root" . "secret" <name> */}}
{{- define "product.pgEnv" -}}
{{- $v := .root.Values -}}
- {name: PGHOST, value: {{ $v.product.database.host | trimSuffix "." | quote }}}
- {name: PGPORT, value: {{ $v.product.database.port | quote }}}
- name: PGUSER
  valueFrom: {secretKeyRef: {name: {{ .secret }}, key: username}}
- name: PGPASSWORD
  valueFrom: {secretKeyRef: {name: {{ .secret }}, key: password}}
{{- end -}}
{{/* For the migrator only: in the workload the attempt would start a new Pod at every returned file.
     Lock below statement below Job, so that the server stops first. */}}
{{- define "product.drLimits" -}}
- {name: DR_ATTEMPT, value: {{ .Values.release.attempt | quote }}}
- {name: DR_LOCK_SECONDS, value: "5"}
- {name: DR_LOCK_TRIES, value: "5"}
- {name: DR_LOCK_PAUSE, value: "10"}
- {name: DR_STATEMENT_SECONDS, value: "120"}
{{- end -}}
{{/* What the final dot did: the name is asked as it is, not first with the search list of the Pod. */}}
{{- define "product.drDns" -}}
dnsConfig: {options: [{name: ndots, value: "1"}]}
{{- end -}}
{{- define "product.drCaVolume" -}}
{name: db-ca, secret: {secretName: db-ca, items: [{key: ca.crt, path: ca.crt}]}}
{{- end -}}
{{- define "product.drCaMount" -}}
{name: db-ca, mountPath: /db-ca, readOnly: true}
{{- end -}}
{{- define "product.drResources" -}}
resources:
  requests: {cpu: 5m, memory: 16Mi}
  limits: {cpu: 500m, memory: 256Mi}
{{- end -}}
{{/* The login of the release that this chart is; the owner's while neither the packaging (ownLogin) nor the file says so. */}}
{{- define "product.appSecret" -}}
{{- if .Values.product.ownLogin }}{{ include "product.loginSecret" . }}{{ else if .Values.release.logins }}db-{{ .Values.release.number | replace "." "-" }}{{ else }}db-credentials{{ end -}}
{{- end -}}
{{/* By digest. localImage is for the proof: an image built in the cluster has no registry and so no digest to pull. */}}
{{- define "product.drImage" -}}
{{- with .Values.product.localImage }}image: {{ . }}
imagePullPolicy: Never{{ else }}image: {{ include "product.image" . }}{{ end -}}
{{- end -}}
