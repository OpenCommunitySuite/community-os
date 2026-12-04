"""Run L1 in a fresh, labelled synthetic stand through 127.0.0.1:23750."""

import argparse
import base64
import http.client
import json
import os
import re
import secrets
import ssl
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from urllib.parse import quote
from uuid import UUID, uuid4

import stand
from check_bank_dbf_conflict import remove_stand

CAMPAIGN_LABEL = 'org.communityos.stand.campaign'
CAMPAIGN = 'issue-53-l1'


def wait_web(port, certificate):
    tls = ssl.create_default_context(cadata=certificate)
    for _ in range(30):
        connection = http.client.HTTPSConnection('127.0.0.1', port, context=tls, timeout=2)
        try:
            connection.request('GET', '/health/ready')
            with connection.getresponse() as response:
                if response.status == 200:
                    return
        except (OSError, http.client.HTTPException):
            pass
        finally:
            connection.close()
        time.sleep(1)
    raise RuntimeError('L1 Web did not become ready over verified HTTPS')


def prepare(docker, config, pfx):
    postgres = stand.PREFIX + '-postgres'
    stand.start_database(docker, config)
    stand.migrate_stand(docker)
    stand.configure_web_role(docker, postgres, config)
    # Enable the real request endpoint. No worker or external transport is started.
    stand.psql(docker, postgres, stand.PLATFORM, """
        GRANT EXECUTE ON FUNCTION platform_provisioning.request_short_recovery(text, uuid, bytea),
            platform_provisioning.short_recovery_issuance(text),
            platform_provisioning.consume_short_recovery(text, uuid, bytea, text, text) TO stand_web;
    """)
    state = docker.ensure_volume('web-state')
    web = docker.ensure_container('web', image=config['image'], start=False, env=[
        'ASPNETCORE_ENVIRONMENT=Production', 'ASPNETCORE_URLS=https://127.0.0.1:8443',
        'ASPNETCORE_Kestrel__Certificates__Default__Path=/run/stand/https.pfx',
        f"ASPNETCORE_Kestrel__Certificates__Default__Password={config['pfx_password']}",
        f"RecoveryDelivery__Key={secrets.token_hex(32)}",
        f"Platform__Database={stand.web_connection(config)}",
        'CommunityRegister__SyntheticStandEnabled=true',
        f"CommunityRegister__Database={stand.web_connection(config, database=stand.REGISTER)}",
    ], mounts=[{'Type': 'volume', 'Source': state, 'Target': '/state'}])
    docker.put_cert(web, pfx)
    docker.call('POST', f'/containers/{web}/start')

    ids = {}
    for account, kind in [('creator', 'creator'), ('administrator', 'user')]:
        ids[account] = UUID(docker.run(
            web, ['dotnet', '/app/web/CommunityOS.Web.dll', 'platform-account', 'add', 'stand-' + account, kind],
            data=(config[f'{account}_password'] + '\n').encode(),
            environment=[f"Platform__Database={stand.web_connection(config, migrator=True)}"],
        ))
    community, other, subject, plot = (uuid4() for _ in range(4))
    stand.psql(docker, postgres, stand.PLATFORM, f"""
        SELECT platform_provisioning.set_recovery_channel('{ids['creator']}', 'email', 'l1@example.invalid');
        INSERT INTO platform_provisioning.community_reservation
            (operation_id,community_id,creator_account_id,request_id,initial_administrator_account_id,display_name)
        VALUES
            (gen_random_uuid(),'{community}','{ids['creator']}',gen_random_uuid(),'{ids['administrator']}','Synthetic L1 register'),
            (gen_random_uuid(),'{other}','{ids['creator']}',gen_random_uuid(),'{ids['creator']}','Synthetic L1 isolated');
        INSERT INTO platform_provisioning.register_availability
            (community_id,community_active,register_enabled)
        VALUES ('{community}',true,true), ('{other}',true,true);
        INSERT INTO platform_provisioning.register_operator
            (community_id,account_id,subject_id,linked,can_read,can_add,addition_basis)
        VALUES ('{community}','{ids['administrator']}','{subject}',true,true,true,'Synthetic L1');
    """)
    stand.psql(docker, postgres, stand.REGISTER, f"""
        INSERT INTO community_register.subject (community_id,id,display_name)
        VALUES ('{community}','{subject}','<b>Synthetic L1</b>');
        INSERT INTO community_register.plot (community_id,id,number) VALUES ('{community}','{plot}','L1-01');
        INSERT INTO community_register.ownership (community_id,plot_id,subject_id)
        VALUES ('{community}','{plot}','{subject}');
        INSERT INTO community_register.personal_account (community_id,id,plot_id,number)
        VALUES ('{community}',gen_random_uuid(),'{plot}','L1-001');
    """)
    return dict(ISSUE53_COMMUNITY=str(community), ISSUE53_OTHER=str(other),
                ISSUE53_ADMIN_ID=str(ids['administrator']))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--image', required=True)
    parser.add_argument('--manifest', type=Path)
    parser.add_argument('--node', required=True)
    parser.add_argument('--edge', required=True)
    parser.add_argument('--powershell', default='pwsh')
    args = parser.parse_args()
    if not re.fullmatch(r'communityos-test-stand:probe-issue-53-[a-z0-9-]+', args.image):
        parser.error('Expected a dedicated issue 53 image tag')
    docker = stand.Docker(23750)
    image_path = '/images/' + quote(args.image, safe='')
    if args.manifest and docker.call('GET', image_path + '/json', missing=True):
        parser.error('Use an unused tag for this build')
    try:
        if args.manifest:
            docker.build(args.image, manifest_path=args.manifest, isolated=True, campaign_id=CAMPAIGN)
        image = docker.call('GET', image_path + '/json')
        if (image['Config'].get('Labels') or {}).get(CAMPAIGN_LABEL) != CAMPAIGN:
            parser.error('Expected the issue-53-l1 image label')
        run(docker, args)
    finally:
        if args.manifest:
            image = docker.call('GET', image_path + '/json', missing=True)
            if image and (image['Config'].get('Labels') or {}).get(CAMPAIGN_LABEL) == CAMPAIGN:
                docker.call('DELETE', image_path)


def run(docker, args):
    stand.PREFIX += '-issue-53-' + secrets.token_hex(8)
    stand.LABELS = {stand.LABEL: stand.PREFIX, CAMPAIGN_LABEL: CAMPAIGN}

    init = subprocess.run([args.powershell, '-NoProfile', '-File', str(Path(__file__).with_name('init.ps1')),
                           '-InMemory', '-Image', args.image], capture_output=True)
    if init.returncode:
        raise RuntimeError('In-memory stand configuration failed')
    material = json.loads(init.stdout)
    config = material['config']
    try:
        fixture = prepare(docker, config, base64.b64decode(material['pfx']))
        with tempfile.TemporaryDirectory(prefix='edge-issue-53-', dir=stand.ROOT) as temp, \
                stand.PrivateRelay(0, docker) as relay:
            port = relay.server_address[1]
            threading.Thread(target=relay.serve_forever, daemon=True).start()
            try:
                wait_web(port, material['pem'])
                env = dict(os.environ, **fixture, TEMP=temp, TMP=temp, TMPDIR=temp,
                           ISSUE53_EDGE=args.edge, ISSUE53_ORIGIN=f'https://127.0.0.1:{port}',
                           ISSUE53_CREATOR_PASSWORD=config['creator_password'],
                           ISSUE53_ADMIN_PASSWORD=config['administrator_password'])
                command = [args.node, str(Path(__file__).with_suffix('.cjs'))]
                if subprocess.run(command, env=env).returncode:
                    raise RuntimeError('L1 browser scenario failed')
                queued = stand.psql(docker, stand.PREFIX + '-postgres', stand.PLATFORM,
                                    'SELECT count(*) FROM platform_provisioning.recovery_delivery;')
                if queued != '1':
                    raise RuntimeError('Expected one recovery job for the known account')
                stand.psql(docker, stand.PREFIX + '-postgres', stand.PLATFORM, f"""
                    UPDATE platform_provisioning.register_operator SET linked=false
                    WHERE community_id='{UUID(fixture['ISSUE53_COMMUNITY'])}';
                """)
                if subprocess.run(command + ['--revoked'], env=env).returncode:
                    raise RuntimeError('L1 register revocation scenario failed')
            finally:
                relay.shutdown()
    finally:
        remove_stand(docker)
        print('PASS: own stand resources removed', flush=True)


if __name__ == '__main__':
    try:
        main()
    except (OSError, RuntimeError, ValueError) as error:
        sys.exit(str(error))
