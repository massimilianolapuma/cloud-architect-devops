# In-cluster Git server of the proof: lighttpd running git-http-backend (smart HTTP).
# Built in the cluster with `minikube -p cad image build`; never pushed to a registry.
FROM docker.io/library/alpine:3.24.4
RUN apk add --no-cache git git-daemon lighttpd lighttpd-mod_auth \
 && test -x /usr/libexec/git-core/git-http-backend \
 && test -f /usr/lib/lighttpd/mod_auth.so && test -f /usr/lib/lighttpd/mod_authn_file.so \
 && git --version && lighttpd -v
COPY lighttpd.conf /etc/lighttpd/lighttpd.conf
COPY entrypoint.sh /usr/local/bin/git-server
COPY tenants-pre-receive /usr/local/share/git-hooks/tenants/pre-receive
# Added to the build context by ../up.sh, from reference/gitops-promotion/git-server.
COPY releases-pre-receive /usr/local/share/git-hooks/releases/pre-receive
RUN chmod 0755 /usr/local/bin/git-server /usr/local/share/git-hooks/*/pre-receive
USER 10001:10001
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/git-server"]
