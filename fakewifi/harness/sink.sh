#!/bin/sh
# guestfwd sink for the upload test: read exactly 2000000 bytes, report the count
exec head -c 2000000 | wc -c | tr -d ' \n'
