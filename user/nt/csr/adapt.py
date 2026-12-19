"""Select the pinned client paths and bind their authority to an explicit view."""
from pathlib import Path
from textwrap import dedent, indent


def select(text, start, end):
    return text[text.index(start):text.index(end, text.index(start) + len(start))]


def replace(text, before, after):
    if text.count(before) != 1:
        raise ValueError(f'Expected one upstream match: {before!r}')
    return text.replace(before, after)


lpc = Path('lpctypes.h').read_text()
port_message = select(lpc, 'typedef struct _PORT_MESSAGE\n', '\n//\n// Local and Remove')
Path('port-message.inc').write_text(port_message)

capture = Path('capture.c').read_text()
allocation = select(capture, 'PCSR_CAPTURE_BUFFER\nNTAPI\nCsrAllocateCaptureBuffer(',
                    'VOID\nNTAPI\nCsrFreeCaptureBuffer(')
allocation = allocation[:allocation.rindex('\n/*')]
allocation = replace(allocation, 'CsrAllocateCaptureBuffer(\n', 'CsrAllocateCaptureBuffer(\n    RbtCsr *Context,\n')
allocation = replace(allocation, 'RtlAllocateHeap(CsrPortHeap, HEAP_ZERO_MEMORY, BufferSize)',
                     'RbtCsrAllocate(Context, BufferSize)')
# These selected functions are private to this guest client, not DLL exports.
for declaration in ('PCSR_CAPTURE_BUFFER', 'ULONG', 'VOID'):
    allocation = replace(allocation, f'{declaration}\nNTAPI\nCsr', f'static {declaration}\nNTAPI\nCsr')
Path('capture.inc').write_text(capture[:capture.index('/* INCLUDES')] + allocation + '\n')

source = Path('connect.c').read_text()
call = select(source, 'NTSTATUS\nNTAPI\nCsrClientCallServer(', '/*\n * @implemented\n */\nHANDLE')
call = replace(call, 'CsrClientCallServer(\n', 'CsrClientCallServer(\n    RbtCsr *Context,\n')
call = replace(call, '    NTSTATUS Status;\n',
               '    NTSTATUS Status;\n    ULONG_PTR CsrPortMemoryDelta = 0 - (ULONG_PTR)Context->Exchange;\n')
# Native RBT does not implement the unrelated in-CSRSS direct-call path.
branch = '    /* Check if we are already inside a CSR Server */\n    if (!InsideCsrProcess)\n    {\n'
server_branch = '    }\n    else\n    {\n        /* This is a server-to-server call */'
client_only = select(call, branch, '    /* Return the CSR Result */')
body = client_only[len(branch):client_only.index(server_branch)]
call = replace(call, client_only, indent(dedent(body), '    ') + '\n')
call = replace(call, '''    Status = NtRequestWaitReplyPort(CsrApiPort,
                                    &ApiMessage->Header,
                                    &ApiMessage->Header);''',
               '    Status = RbtCsrRequest(Context, ApiMessage, CaptureBuffer);')

# Select CsrClientConnectToServer after the upstream LPC/PEB bootstrap. A
# prebound RBT ApiPort replaces NtSecureConnectPort and its shared view.
connect = select(source, '        /* Setup the connect message header */',
                 '\n    }\n    else\n    {\n        /* No connection info')
connect = indent(dedent(connect), '    ')
for function, first in (('CsrAllocateCaptureBuffer', '1,'),
                        ('CsrClientCallServer', '&ApiMessage,'),
                        ('CsrFreeCaptureBuffer', 'CaptureBuffer)')):
    connect = replace(connect, f'{function}({first}', f'{function}(Context, {first}')
header = '''static NTSTATUS
RbtCsrConnectServer(RbtCsr *Context, ULONG ServerId, PVOID ConnectionInfo, PULONG ConnectionInfoSize)
{
    NTSTATUS Status;
    CSR_API_MESSAGE ApiMessage;
    PCSR_CLIENT_CONNECT ClientConnect = &ApiMessage.Data.CsrClientConnect;
    PCSR_CAPTURE_BUFFER CaptureBuffer;

    RtlZeroMemory(&ApiMessage, sizeof(ApiMessage));
'''
Path('connect.inc').write_text(source[:source.index('/* INCLUDES')] + 'static ' + call +
                               header + connect + '\n    return Status;\n}\n')
