"""Run the I-5 budget and expenses check on a synthetic Docker stand."""

import argparse
from contextlib import ExitStack
import hashlib
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys
import threading
import uuid

sys.dont_write_bytecode = True
import stand

BILLING_TABLES = ('expense_distribution_part', 'expense_distribution', 'expense', 'budget_item', 'budget')
LEDGER_TABLES = ('payment', 'cash_acceptance', 'bank_payment', 'obligation')
RUNTIME_INPUTS = ('src', 'global.json', 'Directory.Build.props', 'Directory.Packages.props',
                  '.dockerignore', 'ops/test-stand/Dockerfile')


def git(*args):
    return subprocess.check_output(['git', *args], cwd=stand.ROOT, text=True).strip()


def checked_image(docker, tag):
    image = docker.call('GET', f'/images/{tag}/json')
    source = (image['Config'].get('Labels') or {}).get('org.opencontainers.image.revision', '')
    if not re.fullmatch(r'[0-9a-f]{40}', source):
        raise RuntimeError('Build the image with the full source SHA as its revision label')
    head = git('rev-parse', 'HEAD')
    if git('status', '--porcelain', '--untracked-files=no'):
        raise RuntimeError('The tracked checkout must be clean')
    if git('diff', '--name-only', source, head, '--', *RUNTIME_INPUTS):
        raise RuntimeError('Image and checkout differ in runtime build inputs')
    print(f'Checkout {head}; image source {source}; image {image["Id"]}', flush=True)
    return image['Id']


def seed(sql, community, peer, actors):
    statements = ['BEGIN;']
    for role, (account, subject, cookie) in actors.items():
        digest = hashlib.sha256(bytes.fromhex(cookie)).hexdigest()
        statements.extend([
            f"INSERT INTO platform_provisioning.platform_account (id,login,password_hash,can_create_community) "
            f"VALUES ('{account}','i5-{account}','disabled-test-password',false);",
            f"INSERT INTO platform_provisioning.platform_session (token_digest,account_id,expires_at) "
            f"VALUES (decode('{digest}','hex'),'{account}',now()+interval '10 min');",
        ])
        target = peer if role == 'peer' else community
        basis = "NULL" if role == 'reader' else "'Synthetic I-5 acceptance'"
        if role != 'reader':
            statements.extend([
                "INSERT INTO platform_provisioning.community_reservation "
                "(operation_id,community_id,creator_account_id,request_id,initial_administrator_account_id,display_name) "
                f"VALUES (gen_random_uuid(),'{target}','{account}',gen_random_uuid(),'{account}','Synthetic I-5 {role}');",
                "INSERT INTO platform_provisioning.register_availability (community_id,community_active,billing_enabled) "
                f"VALUES ('{target}',true,true);",
            ])
        statements.append(
            "INSERT INTO platform_provisioning.register_operator "
            "(community_id,account_id,subject_id,linked,can_read_billing,budget_registration_basis,"
            "expense_recognition_basis,expense_allocation_basis) "
            f"VALUES ('{target}','{account}','{subject}',true,true,{basis},{basis},{basis});")
    sql('\n'.join([*statements, 'COMMIT;']))


def clear_platform(sql, scope, actors):
    accounts = ','.join(f"'{account}'" for account, _, _ in actors.values())
    statements = [
        f"DELETE FROM platform_provisioning.{table} WHERE {scope};"
        for table in ('budget_admission', 'register_operator', 'register_availability', 'community_reservation')
    ]
    statements.extend(f"DELETE FROM platform_provisioning.{table} WHERE {column} IN ({accounts});"
                      for table, column in (('platform_session', 'account_id'), ('platform_account', 'id')))
    sql('\n'.join(['BEGIN;', *statements, 'COMMIT;']))


def clear_billing(sql, scope):
    deletes = [f"DELETE FROM community_billing.{table} WHERE {scope};" for table in BILLING_TABLES]
    sql('\n'.join(['BEGIN;', *deletes, 'COMMIT;']))


def run(args):
    docker = stand.Docker(23750)
    image = checked_image(docker, args.image)
    template_path = f'/containers/{args.template_container}'
    template = docker.call('GET', template_path + '/json')
    environment = template['Config']['Env']
    network = template['HostConfig']['NetworkMode']
    if not ((template['Config'].get('Labels') or {}).get(stand.LABEL, '').startswith(stand.PREFIX)
            and 'CommunityRegister__SyntheticStandEnabled=true' in environment
            and network == stand.PREFIX):
        raise RuntimeError('Use a labelled synthetic Web template on the stand network')
    archive = docker.call('GET', template_path + '/archive?path=/run/stand/https.pfx')

    postgres, database_container = docker.container('postgres')
    if not database_container or not database_container['State']['Running']:
        raise RuntimeError('Start the synthetic stand PostgreSQL first')

    def sql_for(key):
        connection = next(value for value in environment if value.startswith(key + '='))
        match = re.search(r'(?:=|;)Database=(communityos_[a-zA-Z0-9_]+)(?:;|$)', connection, re.IGNORECASE)
        if not match:
            raise RuntimeError('Unexpected synthetic database name')
        return lambda sql: stand.psql(docker, postgres, match[1], sql, private=True)

    platform = sql_for('Platform__Database')
    billing = sql_for('CommunityRegister__Database')
    community, peer = (str(uuid.uuid4()) for _ in range(2))
    scope = f"community_id IN ('{community}','{peer}')"
    actors = {role: (uuid.uuid4(), uuid.uuid4(), secrets.token_hex(32)) for role in ('writer', 'reader', 'peer')}
    ledger_query = ' UNION ALL '.join(
        f'SELECT count(*) FROM community_billing.{table} WHERE {scope}' for table in LEDGER_TABLES)
    if billing(ledger_query).splitlines() != ['0'] * len(LEDGER_TABLES):
        raise RuntimeError('Expected an empty synthetic ledger before the check')

    prefix = stand.PREFIX + '-budget-' + secrets.token_hex(4)
    with ExitStack() as cleanup:
        seed(platform, community, peer, actors)
        cleanup.callback(clear_platform, platform, scope, actors)
        cleanup.callback(clear_billing, billing, scope)

        container = docker.call('POST', f'/containers/create?name={prefix}-web', {
            'Image': image, 'Env': environment, 'Labels': {stand.LABEL: prefix},
            'HostConfig': {'NetworkMode': network},
        })['Id']
        cleanup.callback(docker.call, 'DELETE', f'/containers/{container}?force=true&v=false')
        docker.call('PUT', f'/containers/{container}/archive?path=/run/stand', archive,
                    headers={'Content-Type': 'application/x-tar'})
        docker.call('POST', f'/containers/{container}/start')

        stand.PREFIX = prefix
        try:
            with stand.PrivateRelay(0, docker) as relay:
                thread = threading.Thread(target=relay.serve_forever, daemon=True)
                thread.start()
                try:
                    env = dict(os.environ, STAND_ORIGIN=f'https://127.0.0.1:{relay.server_address[1]}',
                               STAND_COMMUNITY=community, STAND_PEER=peer, STAND_SCREENSHOT=str(args.screenshot))
                    env.update({f'STAND_{role.upper()}_COOKIE': actor[2] for role, actor in actors.items()})
                    subprocess.run([args.node, str(Path(__file__).with_suffix('.cjs'))],
                                   env=env, check=True, timeout=240)
                finally:
                    relay.shutdown()
        finally:
            stand.PREFIX = network

        if billing(ledger_query).splitlines() != ['0'] * len(LEDGER_TABLES):
            raise RuntimeError('Expense checks created a payment or an obligation')
        record_counts = ' UNION ALL '.join(
            f'SELECT count(*) FROM community_billing.{table} WHERE {scope}' for table in BILLING_TABLES)
        if billing(record_counts).splitlines() != ['3', '2', '3', '2', '1']:
            raise RuntimeError('Unexpected number of persisted expense, allocation or budget records')
        reader_account = actors['reader'][0]
        if platform(f"SELECT count(*) FROM platform_provisioning.budget_admission "
                    f"WHERE account_id='{reader_account}';") != '0':
            raise RuntimeError('The read-only account received a write admission')
        print('PASS: server persisted one budget, three expenses, two distribution revisions and three parts; no reader admission',
              flush=True)
        print('PASS: no payment, cash acceptance, bank payment or obligation', flush=True)
    print('PASS: removed only this run’s Web container, sessions, grants and synthetic records', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--image', required=True)
    parser.add_argument('--template-container', required=True)
    parser.add_argument('--node', required=True)
    parser.add_argument('--screenshot', type=Path, required=True)
    args = parser.parse_args()
    if not re.fullmatch(r'communityos-test-stand:[a-zA-Z0-9_.-]+', args.image):
        parser.error('Use a communityos-test-stand image')
    if not re.fullmatch(r'communityos-test-stand-[a-zA-Z0-9_.-]+', args.template_container):
        parser.error('Use an existing synthetic stand Web template')
    args.screenshot = args.screenshot.resolve()
    if args.screenshot.is_relative_to(stand.ROOT) or args.screenshot.exists():
        parser.error('Choose a new screenshot path outside the repository')
    try:
        run(args)
    except (RuntimeError, OSError, subprocess.SubprocessError) as error:
        parser.exit(1, f'{error}\n')


if __name__ == '__main__':
    main()
