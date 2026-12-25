# The record store of one hub for stage A: Git over HTTP, the packages of reference/gitops/bootstrap/git-server.
# Built on the machine cad by records.sh, from the folder reference/provider-migration; never pushed.
FROM docker.io/library/alpine:3.24.4@sha256:f59abe656b692d901e184be3445e084786602108599d2a51d229c0f5a48c71bf
RUN apk add --no-cache git git-daemon lighttpd lighttpd-mod_auth
COPY store/init.sh store/pre-receive /opt/store/
COPY stage-a/store/pre-receive stage-a/store/post-receive /opt/test-hooks/
COPY stage-a/store/lighttpd.conf /etc/lighttpd/lighttpd.conf
COPY stage-a/store/entrypoint.sh /usr/local/bin/record-store
RUN chmod 0755 /usr/local/bin/record-store /opt/store/* /opt/test-hooks/* && mkdir -p /srv/git && chown 10001:10001 /srv/git
USER 10001:10001
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/record-store"]
